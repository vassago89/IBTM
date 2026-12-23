using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using IBTM.BackupPlate;
using IBTM.BoltFastening;
using IBTM.BoltFeeder;
using IBTM.Conveyor;
using IBTM.Core;
using IBTM.Device;
using IBTM.Inspection;
using IBTM.NgConveyor;
using IBTM.PcbPlacement;
using IBTM.PcbSupply;
using IBTM.Storage;
using Microsoft.Extensions.Logging;

namespace IBTM;

public sealed class MachineController : INotifyPropertyChanged
{
    private static readonly InputIo[] s_carrierInputs;
    private readonly MachineState _state;
    private readonly MachineFeedbackMonitor _feedback;
    private readonly OperationCancellation _operations;
    private readonly MachineOptions _options;
    private readonly UnitSettings _units;
    private readonly BoltFasteningSettings _fasteningSettings;
    private readonly BackupPlateSettings _backupSettings;
    private readonly RecipeManager _recipes;
    private readonly IIoService _io;
    private readonly IReadOnlyDictionary<MotionGroup, IAxisMotion> _motions;
    private readonly MainConveyor _conveyor;
    private readonly NgCarrierConveyor _ngConveyor;
    private readonly PcbSupplier _pcbSupply;
    private readonly PcbPlacer _pcbPlacement;
    private readonly BoltFasteningStation _fasteningStation;
    private readonly InspectionStation _inspectionStation;
    private readonly BoltFeederUnit _boltFeeder;
    private readonly ILogger<MachineController>? _log;
    private readonly Lock _resetGate;
    private Task _resetTask;
    private readonly ConcurrentQueue<(MachineAlarm Alarm, bool Running, bool NgAlarm, bool NgEjectionPending, bool SilenceBuzzer)> _indicatorNotifications;
    // Last handled notification, not the physical lamp/buzzer state.
    private (MachineAlarm Alarm, bool Running, bool NgAlarm, bool NgEjectionPending)? _lastIndicatorNotification;
    // Device callbacks must not wait for the writer that may be using their device.
    private int _indicatorWriterActive;

    static MachineController()
    {
        s_carrierInputs = [
            InputIo.MainConveyorEntryCarrierDetected,
            InputIo.PcbPlacementHeatSink1Present,
            InputIo.PcbPlacementHeatSink2Present,
            InputIo.BoltFasteningHeatSink1Present,
            InputIo.BoltFasteningHeatSink2Present,
            InputIo.InspectionHeatSink1Present,
            InputIo.InspectionHeatSink2Present,
            InputIo.NgShuttleCarrierDetected,
            InputIo.NgConveyorPosition1Occupied,
            InputIo.NgConveyorPosition2Occupied,
        ];
    }

    public MachineController(
        MachineState state,
        MachineFeedbackMonitor feedback,
        OperationCancellation operations,
        MachineOptions options,
        UnitSettings units,
        BoltFasteningSettings fasteningSettings,
        BackupPlateSettings backupSettings,
        RecipeManager recipes,
        IIoService io,
        MainConveyor conveyor,
        NgCarrierConveyor ngConveyor,
        PcbSupplier pcbSupply,
        PcbPlacer pcbPlacement,
        BoltFasteningStation fasteningStation,
        InspectionStation inspectionStation,
        BoltFeederUnit boltFeeder,
        PcbHistoryWriter pcbHistory,
        IReadOnlyDictionary<MotionGroup, IAxisMotion> motions,
        ILogger<MachineController>? log = null)
    {
        _resetGate = new();
        _resetTask = Task.CompletedTask;
        _indicatorNotifications = new();

        _state = state;
        _feedback = feedback;
        _operations = operations;
        _options = options;
        _units = units;
        _fasteningSettings = fasteningSettings;
        _backupSettings = backupSettings;
        _recipes = recipes;
        _io = io;
        _motions = motions;
        _conveyor = conveyor;
        _ngConveyor = ngConveyor;
        _pcbSupply = pcbSupply;
        _pcbPlacement = pcbPlacement;
        _fasteningStation = fasteningStation;
        _inspectionStation = inspectionStation;
        _boltFeeder = boltFeeder;
        PcbHistory = pcbHistory;
        _log = log;
        if (log is not null)
        {
            AutoUnit[] automaticUnits = [conveyor, pcbSupply, pcbPlacement, fasteningStation,
                inspectionStation, boltFeeder, ngConveyor];
            foreach (var unit in automaticUnits)
                unit.Trace += message => log.LogInformation("{Message}", message);
        }
        state.PropertyChanged += OnMachinePropertyChanged;
        conveyor.Changed += state.Refresh;
        ngConveyor.Changed += OnNgConveyorChanged;
        io.InputChanged += OnInputChanged;
        io.OutputChanged += OnOutputChanged;
        feedback.IoFaulted += OnIoFaulted;
        pcbPlacement.Motion.Feedback.MovingChanged += _ => CheckMotionInterlocks();
        fasteningStation.Motion.Feedback.StateChanged += CheckMotionInterlocks;
        inspectionStation.Motion.Feedback.MovingChanged += _ => CheckMotionInterlocks();
        feedback.Sampled += OnMotionFeedbackSampled;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public PcbHistoryWriter PcbHistory { get; }

    private bool PcbHandlersEnabled => _units.PcbSupply || _units.PcbPlacement;

    public Task StopAsync()
    {
        return Task.Run(Stop);
    }

    public void Stop()
    {
        _log?.LogInformation("Machine STOP requested.");
        Exception? failure = null;
        try
        {
            _operations.Cancel();
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        Action[] stops = [
            StopRunOutputs,
            _motions[MotionGroup.PcbSupply].Stop,
            _motions[MotionGroup.PcbPlacementHandler].Stop,
            _motions[MotionGroup.BoltFastening].Stop,
            _motions[MotionGroup.InspectionGantry].Stop,
            _motions[MotionGroup.BoltFasteningBackup].Stop,
        ];
        foreach (var stop in stops)
        {
            try
            {
                stop();
            }
            catch (Exception exception)
            {
                failure = failure is null ? exception : new AggregateException(failure, exception);
            }
        }

        try
        {
            _state.Refresh();
        }
        catch (Exception exception)
        {
            failure = failure is null ? exception : new AggregateException(failure, exception);
        }

        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }

    public async Task ShutdownAsync()
    {
        // Cancellation callbacks and final feedback reads call synchronous device SDKs.
        await Task.Run(ShutdownHardwareAsync);
    }

    private async Task ShutdownHardwareAsync()
    {
        _log?.LogInformation("Machine shutdown requested.");
        var shutdown = _operations.ShutdownAsync();
        Exception? failure = null;
        try
        {
            StopRunOutputs();
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        // Cleanup may still await cylinder inputs. Keep every monitor alive
        // until command/device cleanup finishes, then stop and join the loops.
        var cleanup = Task.WhenAll(shutdown, _inspectionStation.StopLiveViewAsync());
        try
        {
            await cleanup;
            UpdateMachineIndicators();
        }
        catch (Exception exception)
        {
            var cleanupFailure = cleanup.Exception is { InnerExceptions.Count: > 1 } errors
                ? errors
                : exception;
            failure = failure is null ? cleanupFailure : new AggregateException(failure, cleanupFailure);
        }

        // Command cleanup is not proof that axes moved outside this application have stopped.
        // Check current feedback once, including disabled groups, before completing shutdown.
        foreach (var (group, motion) in _feedback.Motions)
        {
            foreach (var axis in motion.Feedback.Axes)
            {
                Exception? stopFailure = null;
                try
                {
                    if (motion.Feedback.GetAxisState(axis).InMotion)
                        stopFailure = new InvalidOperationException(UiText.Get("The axis still reports motion."));
                }
                catch (Exception exception)
                {
                    stopFailure = exception;
                }

                if (stopFailure is not null)
                {
                    stopFailure = new MotionException(UiText.Format($"Confirm {UiText.Get(group)} {axis} stopped"), stopFailure);
                    failure = failure is null ? stopFailure : new AggregateException(failure, stopFailure);
                }
            }
        }

        try
        {
            await _feedback.StopAsync();
        }
        catch (Exception exception)
        {
            failure = failure is null ? exception : new AggregateException(failure, exception);
        }

        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }

    private void OnMachinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var readinessChanged = e.PropertyName is null or nameof(MachineState.Ready)
            or nameof(MachineState.SafetyReady) or nameof(MachineState.DoorInterlockReady)
            or nameof(MachineState.Alarm);
        if (readinessChanged || e.PropertyName == nameof(MachineState.SetupEnabled))
            NotifyStartChecksChanged();
        if (readinessChanged || e.PropertyName == nameof(MachineState.IsRunning))
        {
            PropertyChanged?.Invoke(this, new(nameof(IsStartAllowed)));
            PropertyChanged?.Invoke(this, new(nameof(IsHomeAllowed)));
            PropertyChanged?.Invoke(this, new(nameof(IsResetAllowed)));
        }
        if (e.PropertyName is null or nameof(MachineState.SetupEnabled))
        {
            PropertyChanged?.Invoke(this, new(nameof(HomeBlock)));
            PropertyChanged?.Invoke(this, new(nameof(IsHomeAllowed)));
        }
        if (e.PropertyName is nameof(MachineState.Alarm) or nameof(MachineState.AutomaticRunning)
            or nameof(MachineState.FeedbackReadiness))
            UpdateMachineIndicators();
    }

    private void OnNgConveyorChanged()
    {
        UpdateMachineIndicators();
        _state.Refresh();
    }

    private static bool IsInspectionXyStopRequired(OutputIo output)
    {
        return output is OutputIo.NgCarrierPickupDown or OutputIo.InspectionProbeDown or OutputIo.InspectionBackupPlateUp;
    }

    private void OnOutputChanged(OutputIo output, bool value)
    {
        if (value && IsInspectionXyStopRequired(output))
            CheckMotionInterlocks();
    }

    private void OnInputChanged(InputIo input, bool value)
    {
        if (MachineState.IsSafetyInput(input))
        {
            var alarm = SafetyAlarm;
            if (alarm != MachineAlarm.None)
            {
                StopAndReportFailure(alarm);
                return;
            }
        }

        if (input == InputIo.AutoMode
            && (value || _state.AutoMode && !_state.AutomaticRunning))
            StopAndReportFailure();

        if (input is InputIo.AutoMode
            or InputIo.PcbPlacementHandlerUp
            or InputIo.PcbPlacementHandlerDown
            or InputIo.PickupHeadUp
            or InputIo.PickupHeadDown
            or InputIo.ShootingHeadUp
            or InputIo.ShootingHeadDown
            or InputIo.NgCarrierPickupUp
            or InputIo.NgCarrierPickupDown
            or InputIo.InspectionBackupPlateUp
            or InputIo.InspectionBackupPlateDown
            or InputIo.InspectionProbeUp
            or InputIo.InspectionProbeDown)
        {
            CheckMotionInterlocks();
        }

        if (Array.IndexOf(s_carrierInputs, input) >= 0
            || input is InputIo.PcbPlacementPcbDetected
                or InputIo.PcbPlacementHandlerUp
                or InputIo.PcbPlacementHandlerDown
                or InputIo.PickupHeadUp
                or InputIo.PickupHeadDown
                or InputIo.ShootingHeadUp
                or InputIo.ShootingHeadDown
                or InputIo.NgCarrierPickupUp
                or InputIo.NgCarrierPickupDown
                or InputIo.InspectionBackupPlateUp
                or InputIo.InspectionBackupPlateDown
                or InputIo.InspectionProbeUp
                or InputIo.InspectionProbeDown)
            _state.Refresh();

        if (input == InputIo.ResetButton && value)
        {
            _log?.LogInformation("Hardware RESET requested.");
            _ = ResetAsync();
        }
    }

    private void OnMotionFeedbackSampled(MotionGroup group, MotionFeedbackSample sample)
    {
        // Check every moving sample: XY can start while Z is already moving,
        // without a local command or a change to the combined IsMoving value.
        if (sample is { Enabled: true, IoReady: true, ReadError: null }
            && group is MotionGroup.PcbPlacementHandler or MotionGroup.BoltFastening or MotionGroup.InspectionGantry
            && _feedback.Motions[group].IsMoving)
            CheckMotionInterlocks();
    }

    private void CheckMotionInterlocks()
    {
        if (_units.BoltFastening
            && _fasteningStation.Motion.Feedback.Command == MotionCommand.Adjustment
            && (!IsManualMotionReady(MotionGroup.BoltFastening)
                || _state.AutomaticRunning
                || _state.IsHoming
                || _state.BoltTestRunning))
        {
            StopAndReportFailure();
        }

        var fasteningBlocked = _units.BoltFastening
            && _fasteningStation.Motion.Feedback.Command != MotionCommand.Adjustment
            && !_fasteningStation.IsHorizontalMoveAllowed
            && _fasteningStation.Motion.Feedback.IsMovingHorizontal;
        var alarm = MachineAlarm.None;
        string? interlockDetail = null;
        if (_units.PcbPlacement
            && _pcbPlacement.Lift != StationCylinderState.Up
            && _pcbPlacement.Motion.Feedback.IsMoving
            && (_pcbPlacement.Motion.Feedback.Command != MotionCommand.Adjustment
                || _pcbPlacement.Motion.Feedback.IsMovingHorizontal
                || !IsManualMotionReady(MotionGroup.PcbPlacementHandler)
                || _state.AutomaticRunning
                || _state.IsHoming))
        {
            alarm = MachineAlarm.PcbPlacement;
            interlockDetail = UiText.Format($"PCB placement axis movement requires the handler lift Up. Current lift: {UiText.Get(_pcbPlacement.Lift)}.");
        }
        else if (fasteningBlocked)
        {
            alarm = MachineAlarm.BoltFastening;
            interlockDetail = UiText.Format($"Fastening horizontal movement requires both heads Up. Current pickup head: {UiText.Get(_fasteningStation.PickupHeadPosition)}; shooting head: {UiText.Get(_fasteningStation.ShootingHeadPosition)}.");
        }
        else if (_units.Inspection && _inspectionStation.Motion.Feedback.IsMoving)
        {
            if (!_inspectionStation.IsProbeRetracted)
            {
                alarm = MachineAlarm.Inspection;
                interlockDetail = UiText.Get("Raise the inspection probe before XY movement");
            }
            else if (!_inspectionStation.IsBackupLowered)
            {
                alarm = MachineAlarm.Inspection;
                interlockDetail = UiText.Get("Lower the S3 backup before XY movement");
            }
            else if (!_inspectionStation.IsRaised)
            {
                alarm = MachineAlarm.NgCarrierTransfer;
                interlockDetail = UiText.Format($"Inspection XY requires the NG pickup Up and its down output OFF. Current lift: {UiText.Get(_inspectionStation.Lift)}.");
            }
        }

        if (alarm != MachineAlarm.None)
        {
            StopAndReportFailure(
                _state.IsError ? _state.Alarm : alarm,
                new MotionInterlockException(interlockDetail!));
        }
    }

    private void StopAndReportFailure(MachineAlarm alarm = MachineAlarm.None, Exception? cause = null)
    {
        Exception? failure = null;
        try
        {
            if (alarm != MachineAlarm.None)
                _state.SetError(alarm, cause);
        }
        catch (Exception exception)
        {
            // An alarm subscriber can fail while cancelling a native motion.
            // Still attempt STOP on the remaining devices.
            failure = exception;
        }

        try
        {
            Stop();
        }
        catch (Exception exception)
        {
            failure = failure is null ? exception : new AggregateException(failure, exception);
        }

        if (failure is null)
            return;
        if (failure is not IOException and not MotionException
            && (failure is not AggregateException aggregate
                || aggregate.Flatten().InnerExceptions.Any(error => error is not IOException and not MotionException)))
            ExceptionDispatchInfo.Throw(failure);

        // A failed actuator STOP must not terminate the input/motion feedback loop.
        // Preserve the trip alarm; attach or log the additional device failure.
        _state.SetError(_state.IsError ? _state.Alarm : MachineAlarm.StopFailed, failure);
    }

    private MachineAlarm SafetyAlarm
    {
        get
        {
            if (_options.UseEmergencyStop && !_state.EmergencyStopReleased)
                return MachineAlarm.EmergencyStop;
            // An open door blocks START, but only trips equipment that is running.
            if (!_state.DoorInterlockReady && _state.IsRunningFor(includeOperations: false))
                return MachineAlarm.DoorOpen;
            return _options.UseAirPressureInterlock && !_state.AirPressureOk
                ? MachineAlarm.AirPressureLow
                : MachineAlarm.None;
        }
    }

    internal void StopRunOutputs()
    {
        // One device's failed STOP must not skip STOP on the remaining devices.
        Action[] stops = [
            _conveyor.Stop,
            _boltFeeder.Stop,
            () => _fasteningStation.StopShooting(),
            () => _fasteningStation.StopIoStart(FasteningHead.Pickup),
            () => _fasteningStation.StopIoStart(FasteningHead.Shooting),
            _ngConveyor.Stop,
            _pcbSupply.StopUpstream,
        ];
        List<Exception>? failures = null;
        foreach (var stop in stops)
        {
            try
            {
                stop();
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is not null)
            throw new AggregateException(UiText.Get("One or more devices could not be stopped."), failures);
    }

    private static bool IsMotionFailure(Exception exception)
    {
        return exception is MotionException
            || exception is AggregateException aggregate
                && aggregate.Flatten().InnerExceptions.Any(error => error is MotionException);
    }

    private void OnIoFaulted(Exception exception)
    {
        StopAndReportFailure(MachineAlarm.IoCommunication, exception);
    }

    public async Task InitializeAsync()
    {
        _log?.LogInformation("Machine initialization started.");
        using (var operation = _operations.TryBegin())
        {
            if (operation is null)
                return;
            var (alarm, error) = await InitializeHardwareAsync(operation.Token);
            if (alarm == MachineAlarm.None)
            {
                operation.Token.ThrowIfCancellationRequested();
                alarm = SafetyAlarm;
            }

            if (alarm == MachineAlarm.None)
                _state.Refresh();
            else
                _state.SetError(alarm, error);
        }

        UpdateMachineIndicators();
        _log?.LogInformation("Machine initialization finished. Alarm={Alarm}.", _state.Alarm.ToString());
    }

    private async Task InitializeIoAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _log?.LogInformation("Control I/O initialization started.");
        // Keep SDK initialization off the input notification thread.
        await Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                _io.Initialize();
                cancellationToken.ThrowIfCancellationRequested();
                _log?.LogInformation("Control I/O readiness check started.");
                _io.CheckReady();
            },
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        StopRunOutputs();
        _io.SetOutput(OutputIo.MainConveyorForward, true);
        _io.SetOutput(OutputIo.NgConveyorReverse, false);
        _log?.LogInformation("Control I/O initialization and readiness check completed.");
    }

    private async Task<(MachineAlarm Alarm, Exception? Error)> InitializeHardwareAsync(
        CancellationToken cancellationToken)
    {
        var alarm = MachineAlarm.IoCommunication;
        try
        {
            try
            {
                await InitializeIoAsync(cancellationToken);
            }
            finally
            {
                // Keep input feedback available for recovery even if initialization fails.
                if (!cancellationToken.IsCancellationRequested)
                    await _feedback.StartAsync();
            }

            cancellationToken.ThrowIfCancellationRequested();
            alarm = MachineAlarm.MotionUnavailable;
            if (_units.PcbSupply)
            {
                _log?.LogInformation("PCB supply motion initialization started.");
                _motions[MotionGroup.PcbSupply].Initialize();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (_units.PcbPlacement)
            {
                _log?.LogInformation("PCB placement motion initialization started.");
                _motions[MotionGroup.PcbPlacementHandler].Initialize();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (_units.BoltFastening)
            {
                _log?.LogInformation("Bolt fastening motion initialization started.");
                _motions[MotionGroup.BoltFastening].Initialize();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (_units.Inspection)
            {
                _log?.LogInformation("Inspection motion initialization started.");
                _motions[MotionGroup.InspectionGantry].Initialize();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (_units.IsMotionEnabled(MotionGroup.BoltFasteningBackup))
            {
                _log?.LogInformation("S2 backup motion initialization started.");
                _motions[MotionGroup.BoltFasteningBackup].Initialize();
                cancellationToken.ThrowIfCancellationRequested();
            }
            _log?.LogInformation("Motion initialization completed.");

            cancellationToken.ThrowIfCancellationRequested();
            if (_units.Inspection)
            {
                alarm = MachineAlarm.Inspection;
                _log?.LogInformation("Vision / lighting initialization started.");
                await _inspectionStation.InitializeVisionAsync(cancellationToken);
                _log?.LogInformation("Vision / lighting initialization completed.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (_units.BoltFastening)
            {
                alarm = MachineAlarm.BoltFastening;
                _log?.LogInformation("Bolt controller readiness check started.");
                await _fasteningStation.CheckReadyAsync(cancellationToken);
                _log?.LogInformation("Bolt controller readiness check completed.");
            }
            return (MachineAlarm.None, null);
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (alarm, exception);
        }
    }

    public bool IsStartAllowed => _state.Available
        && IsStartAllowedFor(GetStartBlocks(_state.FeedbackReadiness).FirstOrDefault(), _state.IsRunning);

    public StartBlockReason StartBlock
    {
        get
        {
            var block = GetStartBlocks(_state.FeedbackReadiness).FirstOrDefault();
            return block != StartBlockReason.None || _state.AutomaticRunning ? block : GetStartMaterialBlock();
        }
    }

    public IReadOnlyDictionary<StartArea, StartCheckState> StartChecks =>
        Enum.GetValues<StartArea>().ToDictionary(area => area, GetStartCheck);

    internal StartCheckState GetStartCheck(StartArea area)
    {
        var enabled = area switch
        {
            StartArea.Supply => _units.PcbSupply,
            StartArea.Placement or StartArea.Station1 => _units.PcbPlacement,
            StartArea.PickupHead or StartArea.ShootingHead or StartArea.Station2 => _units.BoltFastening,
            StartArea.Station3 => _units.Inspection,
            _ => throw new ArgumentOutOfRangeException(nameof(area)),
        };
        if (!enabled)
            return StartCheckState.Disabled;
        if (!_io.IsReady)
            return StartCheckState.Unknown;

        switch (area)
        {
            case StartArea.Supply:
                // An open Supply gripper can see a PCB below without holding it.
                if (!_io.GetInput(InputIo.PcbSupplyPcbDetected) || _pcbSupply.Gripper == PcbSupplyCylinderState.Backward)
                    return StartCheckState.Empty;
                return _pcbSupply.IsHandoffRestartAllowed ? StartCheckState.HandoffReady : StartCheckState.MaterialRemaining;
            case StartArea.Placement:
                if (PlacementStartBlock is not null)
                    return StartCheckState.MaterialRemaining;
                return _pcbPlacement.PcbSecured ? StartCheckState.PlacementReady : StartCheckState.Empty;
            case StartArea.PickupHead:
                return !_state.AutomaticRunning && _io.GetInput(InputIo.PickupHeadVacuumDetected)
                    && !_fasteningStation.IsPickupBoltReuseAllowed(
                        _fasteningStation.Station.IsRestartAllowed ? null : RemainingFasteningBolts)
                    ? StartCheckState.MaterialRemaining : StartCheckState.Ready;
            case StartArea.ShootingHead:
                return _io.GetInput(InputIo.ShootingHeadVacuumDetected) ? StartCheckState.ReleaseOnStart : StartCheckState.Empty;
            case StartArea.Station1 or StartArea.Station2:
                var station = area == StartArea.Station1 ? _pcbPlacement.Station : _fasteningStation.Station;
                if (!station.CarrierPresent)
                    return StartCheckState.Empty;
                if (station.Completed)
                    return StartCheckState.Completed;
                if (area == StartArea.Station1 && _pcbPlacement.PcbSecured && PlacementStartBlock is null)
                    return StartCheckState.PlacementReady;
                return station.IsRestartAllowed ? StartCheckState.ReworkReady : StartCheckState.UnfinishedCarrier;
            case StartArea.Station3:
                if (!_inspectionStation.IsTransferPending && _inspectionStation.Gripper == NgTransferGripperState.Closed)
                    return StartCheckState.NgGripperCheckRequired;
                if (!_inspectionStation.Station.CarrierPresent)
                    return StartCheckState.Empty;
                return _inspectionStation.Station.Completed ? StartCheckState.Completed : StartCheckState.ReinspectOnStart;
            default:
                throw new ArgumentOutOfRangeException(nameof(area));
        }
    }

    internal string? PlacementStartBlock
    {
        get
        {
            if (!_io.GetInput(InputIo.PcbPlacementVacuumDetected))
            {
                if (_io.GetOutput(OutputIo.PcbPlacementVacuumEjector))
                    return UiText.Get("Placement: vacuum output ON without suction. Check the PCB and release vacuum.");
                return _io.GetInput(InputIo.PcbPlacementPcbDetected) && _pcbPlacement.IsIpmSupportEngaged != false
                    ? UiText.Get("Check the PCB on the Placement IPM support before starting a new handoff.") : null;
            }
            if (!_pcbPlacement.PcbSecured)
                return UiText.Get("Placement: vacuum is ON but the PCB is not detected. Check the grip.");
            var station = _pcbPlacement.Station;
            if (!station.CarrierSeated || _pcbPlacement.TargetHeatSink is not { } target
                || station.Assemblies.Any(item => item.IsPlacementCompleted && !station.IsHeatSinkPresent(item.HeatSink)))
                return UiText.Get("Check the held PCB and the remaining placement target at S1.");
            if (_pcbPlacement.Lift != StationCylinderState.Up || _io.GetOutput(OutputIo.PcbPlacementIpmDown)
                || _pcbPlacement.IsIpmSupportEngaged is null
                || !MotionServiceBase.IsReadyAndStopped(_pcbPlacement.Motion.Feedback))
                return UiText.Get("Placement: check lift up, IPM up, support feedback and stopped axes.");
            if (_pcbSupply.PcbReleased && !_io.GetOutput(OutputIo.PcbSupplyIpmFixerForward))
                return null;
            if (_units.PcbSupply && _pcbPlacement.IsAtPlacementY(target)
                && (_pcbSupply.IsHandoffRestartAllowed || !_io.GetInput(InputIo.PcbSupplyPcbDetected)))
                return null;
            if (!_pcbSupply.IsHoldingAtHandoff || !_pcbPlacement.IsHoldingAtReceive)
                return UiText.Get("Check both handoff positions and grips, or the Placement Y for the first unfinished heat sink.");
            return null;
        }
    }

    internal void NotifyStartChecksChanged()
    {
        PropertyChanged?.Invoke(this, new(nameof(StartChecks)));
    }

    public StartBlockReason GetStartMaterialBlock(
        BackupPlateStation.Job? resumeFastening = null, BackupPlateStation.Job? resumePlacement = null)
    {
        var checks = StartChecks;
        if (checks.Values.Contains(StartCheckState.Unknown))
            return StartBlockReason.IoUnavailable;
        if (checks.Values.Contains(StartCheckState.NgGripperCheckRequired))
            return StartBlockReason.NgGripperCheckRequired;
        if (checks.Values.Contains(StartCheckState.MaterialRemaining))
            return StartBlockReason.MaterialRemaining;
        if (resumeFastening is not null && !IsFasteningResumeAllowed(resumeFastening)
            || resumePlacement is not null && !IsPlacementResumeAllowed(resumePlacement)
            || checks.Any(check => check.Value == StartCheckState.UnfinishedCarrier
                && !(check.Key == StartArea.Station2 && resumeFastening is not null)
                && !(check.Key == StartArea.Station1 && resumePlacement is not null)))
            return StartBlockReason.UnfinishedCarrier;
        return StartBlockReason.None;
    }

    public bool IsPlacementResumeAllowed(BackupPlateStation.Job job)
    {
        return _units.PcbPlacement && _io.IsReady
            && ReferenceEquals(job, _pcbPlacement.Station.CurrentJob)
            && _pcbPlacement.Station.CarrierSeated && !_pcbPlacement.Station.Completed
            && _pcbPlacement.Station.Assemblies.Any(assembly => assembly.IsPlacementCompleted)
            && _pcbPlacement.Station.Assemblies.All(assembly => !assembly.IsPlacementCompleted
                || _pcbPlacement.Station.IsHeatSinkPresent(assembly.HeatSink));
    }

    public void CompletePlacement(
        BackupPlateStation.Job job, HeatSinkSlot heatSink, CancellationToken cancellationToken = default)
    {
        using var operation = _operations.TryBegin(cancellationToken)
            ?? throw new InvalidOperationException(UiText.Get("Stop the machine before changing carrier work."));
        if (!_state.Available || _state.IsRunningFor(includeOperations: false))
            throw new InvalidOperationException(UiText.Get("Stop the machine and check I/O before changing carrier work."));
        if (!Enum.IsDefined(heatSink))
            throw new ArgumentOutOfRangeException(nameof(heatSink));
        var station = _pcbPlacement.Station;
        station.RequireCurrentJob(job);
        operation.Token.ThrowIfCancellationRequested();
        if (!station.IsHeatSinkPresent(heatSink))
            throw new InvalidOperationException(UiText.Get("No heat sink is detected at this position."));
        if (station.Completed)
            throw new InvalidOperationException(UiText.Get("Placement work is already complete."));

        station.GetAssembly(job, heatSink).IsPlacementCompleted = true;
        station.Restart(job);
        _log?.LogWarning("Operator marked PCB placement complete: job={Job}, heatSink={HeatSink}.", job.Id, heatSink);
        NotifyStartChecksChanged();
    }

    internal static bool IsPreliminaryCompletionAllowed(FasteningHead head, BoltResult? result)
    {
        return head == FasteningHead.Pickup
            && result is null or { Stage: BoltFasteningStage.Preliminary, Source: BoltResultSource.Interrupted };
    }

    public void ChangeBoltWork(
        BackupPlateStation.Job job, Guid boltId, BoltWorkAction action, CancellationToken cancellationToken = default)
    {
        using var operation = _operations.TryBegin(cancellationToken)
            ?? throw new InvalidOperationException(UiText.Get("Stop the machine before changing carrier work."));
        if (!_state.Available || _state.IsRunningFor(includeOperations: false))
            throw new InvalidOperationException(UiText.Get("Stop the machine and check I/O before changing carrier work."));
        var station = _fasteningStation.Station;
        station.RequireCurrentJob(job);
        var bolt = _recipes.Current.Pcb.BoltPoints.SingleOrDefault(point => point.Id == boltId)
            ?? throw new InvalidOperationException(UiText.Get("The selected bolt is no longer in the recipe."));
        operation.Token.ThrowIfCancellationRequested();
        if (!station.IsHeatSinkPresent(bolt.HeatSink))
            throw new InvalidOperationException(UiText.Get("No heat sink is detected at this position."));

        var previous = bolt.Head == FasteningHead.Pickup
            ? station.Assemblies.FirstOrDefault(assembly => assembly.HeatSink == bolt.HeatSink)?.PickupBoltResults.GetValueOrDefault(bolt.Id)
            : null;
        BoltResult? result;
        switch (action)
        {
            case BoltWorkAction.CompletePreliminary:
                if (!IsPreliminaryCompletionAllowed(bolt.Head, previous))
                    throw new InvalidOperationException(UiText.Get("Pre-tightening cannot be marked complete for this bolt."));
                result = new(true, null, BoltResultSource.Manual)
                {
                    RecordedAt = DateTimeOffset.Now,
                    Stage = BoltFasteningStage.Preliminary,
                    ToolHead = FasteningHead.Pickup,
                };
                break;
            case BoltWorkAction.Complete:
                result = new(true, null, BoltResultSource.Manual)
                {
                    RecordedAt = DateTimeOffset.Now,
                    Stage = bolt.Head == FasteningHead.Pickup ? BoltFasteningStage.Final : BoltFasteningStage.Single,
                    PreliminaryResult = previous is { Stage: BoltFasteningStage.Preliminary, Success: true }
                        or { IsPreliminaryNgExcluded: true }
                        ? previous : previous?.PreliminaryResult ?? previous?.PreviousFinalResult?.PreliminaryResult,
                };
                break;
            case BoltWorkAction.Rework:
                result = null;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
        station.GetAssembly(job, bolt.HeatSink).ChangeBoltResult(bolt.Head, bolt.Id, result);
        station.Restart(job);
        _log?.LogWarning("Operator changed bolt work: job={Job}, bolt={Bolt}, head={Head}, action={Action}.",
            job.Id, bolt.Id, bolt.Head, action);
        NotifyStartChecksChanged();
    }

    public void ChangeCarrierWork(
        StartArea area, BackupPlateStation.Job job, CarrierWorkAction action, CancellationToken cancellationToken = default)
    {
        using var operation = _operations.TryBegin(cancellationToken)
            ?? throw new InvalidOperationException(UiText.Get("Stop the machine before changing carrier work."));
        if (!_state.Available || _state.IsRunningFor(includeOperations: false))
            throw new InvalidOperationException(UiText.Get("Stop the machine and check I/O before changing carrier work."));
        var station = area switch
        {
            StartArea.Station1 => _pcbPlacement.Station,
            StartArea.Station2 => _fasteningStation.Station,
            StartArea.Station3 => _inspectionStation.Station,
            _ => throw new ArgumentOutOfRangeException(nameof(area)),
        };
        station.RequireCurrentJob(job);
        operation.Token.ThrowIfCancellationRequested();
        if (!station.CarrierPresent)
            throw new InvalidOperationException(UiText.Get("No carrier is detected at this station."));
        switch (action)
        {
            case CarrierWorkAction.Complete:
                // This skips station work, but never manufactures a passing quality result.
                station.Complete(job);
                break;
            case CarrierWorkAction.Clear:
                foreach (var assembly in station.Assemblies)
                {
                    switch (area)
                    {
                        case StartArea.Station1:
                            assembly.IsPlacementCompleted = false;
                            break;
                        case StartArea.Station2:
                            assembly.ClearFasteningResults();
                            break;
                        case StartArea.Station3:
                            assembly.ClearInspectionResults();
                            break;
                    }
                }
                station.Restart(job, allowStart: true);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
        _log?.LogWarning("Operator changed carrier work: {Area}, job={Job}, action={Action}.", area, job.Id, action);
        NotifyStartChecksChanged();
    }

    private bool IsStartAllowedFor(StartBlockReason block, bool running)
    {
        return !_operations.IsShuttingDown
            && !running
            && block == StartBlockReason.None;
    }

    public IEnumerable<StartBlockReason> GetStartBlocks(MotionReadiness motion)
    {
        if (_state.Alarm == MachineAlarm.EmergencyStop)
            yield return StartBlockReason.EmergencyStop;
        if (_state.Alarm == MachineAlarm.DoorOpen)
            yield return StartBlockReason.DoorOpen;
        if (_state.Alarm == MachineAlarm.AirPressureLow)
            yield return StartBlockReason.AirPressure;
        if (_state.IsError && _state.Alarm is not (MachineAlarm.EmergencyStop or MachineAlarm.DoorOpen or MachineAlarm.AirPressureLow))
            yield return StartBlockReason.Alarm;
        if (!_state.Available)
        {
            yield return StartBlockReason.IoUnavailable;
            yield break;
        }
        if (_state.Alarm != MachineAlarm.EmergencyStop && _options.UseEmergencyStop && !_state.EmergencyStopReleased)
            yield return StartBlockReason.EmergencyStop;
        if (_state.Alarm != MachineAlarm.AirPressureLow && _options.UseAirPressureInterlock && !_state.AirPressureOk)
            yield return StartBlockReason.AirPressure;
        if (motion.Faulted)
            yield return StartBlockReason.MotionFault;
        if (!motion.ServosOn || !_state.ServoMainContactorOn)
            yield return StartBlockReason.ServoOff;
        if (_state.Alarm != MachineAlarm.DoorOpen && !_state.DoorInterlockReady)
            yield return StartBlockReason.DoorOpen;
        if (!motion.Homed)
            yield return StartBlockReason.HomeRequired;
        if (!_units.IsAnyUnitEnabled)
            yield return StartBlockReason.NoUnitEnabled;
    }

    private Guid[] RemainingFasteningBolts
    {
        get
        {
            var station = _fasteningStation.Station;
            return _recipes.Current.Pcb.GetFasteningPoints(_fasteningSettings.FirstFasteningHead)
                .Where(bolt => station.IsHeatSinkPresent(bolt.HeatSink))
                .Where(bolt =>
                {
                    var assembly = station.Assemblies.FirstOrDefault(item => item.HeatSink == bolt.HeatSink);
                    return (assembly?.ShootingBoltResults.GetValueOrDefault(bolt.Id)
                        ?? assembly?.PickupBoltResults.GetValueOrDefault(bolt.Id)) is not { IsComplete: true };
                }).Select(bolt => bolt.Id).ToArray();
        }
    }

    public bool IsFasteningResumeAllowed(BackupPlateStation.Job job)
    {
        return _units.BoltFastening
            && ReferenceEquals(job, _fasteningStation.Station.CurrentJob)
            && _fasteningStation.Station.CarrierSeated && !_fasteningStation.Station.Completed
            && !_fasteningStation.Station.Assemblies.Any(assembly => assembly.IsFasteningInterrupted);
    }

    public async Task StartAsync(
        CancellationToken cancellationToken = default, BackupPlateStation.Job? resumeFastening = null,
        BackupPlateStation.Job? resumePlacement = null)
    {
        await Task.Run(async () =>
        {
            var failureAlarm = MachineAlarm.MotionUnavailable;
            OperationCancellation.Operation? operation = null;
            try
            {
                operation = _operations.TryBegin(cancellationToken);
                if (operation is null)
                    return;
                cancellationToken = operation.Token;
                if (!IsStartAllowedFor(
                    GetStartBlocks(_feedback.ReadLiveReadiness()).FirstOrDefault(), _state.IsRunningFor(includeOperations: false)))
                    return;
                operation.Token.ThrowIfCancellationRequested();

                if (GetStartMaterialBlock(resumeFastening, resumePlacement) != StartBlockReason.None)
                    return;
                var heldTarget = _units.PcbPlacement && _pcbPlacement.PcbSecured ? _pcbPlacement.TargetHeatSink : null;
                var supplyHolding = _units.PcbSupply && _pcbSupply.PcbSecured;
                var sharedPcb = heldTarget is not null && supplyHolding && _pcbPlacement.IsHoldingAtReceive;
                var clearHandoff = _units.PcbPlacement && heldTarget is null && supplyHolding;
                var placementJob = heldTarget is not null ? _pcbPlacement.Station.CurrentJob : resumePlacement;
                var placementTargets = placementJob is null ? null
                    : Enum.GetValues<HeatSinkSlot>().Where(_pcbPlacement.Station.IsHeatSinkPresent).ToArray();

                if (resumePlacement is not null)
                    _log?.LogInformation("Operator confirmed placement resume: job={Job}, completed={Targets}.",
                        resumePlacement.Id, string.Join(", ", _pcbPlacement.Station.Assemblies
                            .Where(assembly => assembly.IsPlacementCompleted).Select(assembly => assembly.HeatSink)));

                // Only an accepted START clears work from stations that are now empty.
                if (!_pcbPlacement.Station.CarrierPresent)
                    _pcbPlacement.Station.ClearJob();
                if (!_fasteningStation.Station.CarrierPresent)
                    _fasteningStation.Station.ClearJob();
                if (!_inspectionStation.Station.CarrierPresent)
                    _inspectionStation.Station.ClearJob();

                // Rework approval is good for one START attempt, even if preparation is cancelled.
                var rework = new[] { _pcbPlacement.Station, _fasteningStation.Station, _inspectionStation.Station }
                    .Where(station => station.IsRestartAllowed)
                    .Select(station => (Station: station, Job: station.CurrentJob)).ToArray();
                void ConsumeReworkApproval()
                {
                    foreach (var (station, job) in rework)
                        if (station.CurrentJob == job)
                            station.Restart(job);
                }

                var startedInManual = _state.ManualMode;
                var feedbackStartedAt = Stopwatch.GetTimestamp();
                void StopWhenOperationBecomesUnavailable()
                {
                    if (operation.IsCancellationRequested)
                        return;
                    if (_state.IsError)
                    {
                        operation.Cancel();
                        return;
                    }

                    try
                    {
                        var modeReady = _state.ManualMode == startedInManual;
                        // An unsafe DI already requires a stop. Do not wait for unrelated
                        // axis diagnostics before requesting it; safe operation still uses live SDK feedback.
                        if (!_io.IsReady
                            || !modeReady
                            || !_state.SafetyReady
                            || !_state.DoorInterlockReady)
                        {
                            _log?.LogInformation("Automatic stop: I/O, selector, emergency stop, air or door condition changed.");
                            operation.Cancel();
                            return;
                        }

                        if (!_state.AutomaticRunning && placementJob is not null
                            && (!ReferenceEquals(placementJob, _pcbPlacement.Station.CurrentJob)
                                || !_pcbPlacement.Station.CarrierSeated
                                || heldTarget is not null && (!_pcbPlacement.PcbSecured || _pcbPlacement.TargetHeatSink != heldTarget)
                                || resumePlacement is not null && !IsPlacementResumeAllowed(resumePlacement)
                                || Enum.GetValues<HeatSinkSlot>().Any(target =>
                                    _pcbPlacement.Station.IsHeatSinkPresent(target) != placementTargets!.Contains(target))))
                        {
                            _log?.LogInformation("Placement resume cancelled: reviewed carrier or heat-sink feedback changed during START preparation.");
                            operation.Cancel();
                            return;
                        }

                        if (!_state.ServoMainContactorOn)
                        {
                            _state.SetError(MachineAlarm.MotionUnavailable);
                        }
                        else
                        {
                            // Motion faults are handled by the acquisition sample below.
                            // DI/state notifications must not start another full native scan.
                            return;
                        }
                    }
                    catch (Exception exception)
                    {
                        _state.SetError(MachineAlarm.MotionUnavailable, exception);
                    }

                    operation.Cancel();
                }

                void StopWhenMotionFeedbackBecomesUnavailable(MotionGroup group, MotionFeedbackSample sample)
                {
                    // Live admission already checked the equipment. Do not apply a scan that
                    // began before this run (for example, while Home was still completing).
                    if (operation.IsCancellationRequested
                        || sample.StartedAt < feedbackStartedAt
                        || !sample.Enabled
                        || !_units.IsMotionEnabled(group))
                        return;
                    if (_state.IsError)
                    {
                        operation.Cancel();
                        return;
                    }

                    var motion = sample.Readiness;
                    if (sample.IoReady
                        && sample.ReadError is null
                        && motion.Homed
                        && motion.ServosOn
                        && !motion.Faulted)
                        return;
                    // Consume the completed scan, not a second native read that could miss a
                    // transient fault. Disabled axes have already been excluded from this snapshot.
                    try
                    {
                        _state.SetError(
                            sample.IoReady ? MachineAlarm.MotionUnavailable : MachineAlarm.IoCommunication,
                            sample.ReadError ?? new InvalidOperationException(
                                UiText.Format($"Motion feedback {group} became unavailable during automatic operation: homed={motion.Homed}, servosOn={motion.ServosOn}, faulted={motion.Faulted}.")));
                    }
                    finally
                    {
                        operation.Cancel();
                    }
                }

                try
                {
                    if (placementJob is not null)
                    {
                        _pcbPlacement.Changed += StopWhenOperationBecomesUnavailable;
                        StopWhenOperationBecomesUnavailable();
                        operation.Token.ThrowIfCancellationRequested();
                    }
                    var (startAlarm, startError) = await InitializeHardwareAsync(operation.Token);
                    if (startAlarm != MachineAlarm.None)
                    {
                        _state.SetError(startAlarm, startError);
                        return;
                    }
                    operation.Token.ThrowIfCancellationRequested();

                    _state.Changed += StopWhenOperationBecomesUnavailable;
                    _feedback.Sampled += StopWhenMotionFeedbackBecomesUnavailable;
                    StopWhenOperationBecomesUnavailable();
                    if (operation.IsCancellationRequested)
                    {
                        return;
                    }

                    // Initialization can change drive feedback. Recheck once before motion;
                    // ongoing supervision then belongs to the shared acquisition loop.
                    var motion = _feedback.ReadLiveReadiness();
                    operation.Token.ThrowIfCancellationRequested();
                    if (!motion.Homed || !motion.ServosOn || motion.Faulted)
                    {
                        _state.SetError(MachineAlarm.MotionUnavailable);
                        return;
                    }

                    if (_units.BoltFastening)
                    {
                        failureAlarm = MachineAlarm.BoltFastening;
                        await _fasteningStation.SetVacuumAsync(FasteningHead.Shooting, false, operation.Token);
                        await _io.WaitForInputAsync(InputIo.ShootingHeadVacuumDetected, false,
                            operation.Token, requireCurrent: true);
                    }
                    await RaiseCylindersAsync(operation, placementConfirmed: _units.PcbPlacement
                        && (resumePlacement is not null || _pcbPlacement.Station.Completed));

                    // A stop during pickup lift can leave the S3 backup up under the held carrier.
                    if (_units.Inspection && _inspectionStation.IsTransferPending && !_inspectionStation.IsBackupLowered)
                    {
                        failureAlarm = MachineAlarm.NgCarrierTransfer;
                        if (!_inspectionStation.IsAtCarrierPickup || !_inspectionStation.IsProbeRetracted)
                            throw new MotionInterlockException(UiText.Get("Check the S3 pickup position and raise the LVDT."));
                        if (!_inspectionStation.IsRaised || _inspectionStation.Gripper != NgTransferGripperState.Closed
                            || _inspectionStation.Station.CarrierPresent || _io.GetOutput(OutputIo.MainConveyorRun))
                            throw new MotionInterlockException(UiText.Get("To resume NG transfer, confirm pickup up, gripper closed, S3 empty and main conveyor stopped."));
                        await _inspectionStation.Station.SetBackupPlateUpAsync(false, operation.Token);
                    }

                    if (_units.MainConveyor)
                    {
                        failureAlarm = MachineAlarm.MainConveyor;
                        await _conveyor.PrepareEmptyStationsAsync(operation.Token);
                    }

                    StopWhenOperationBecomesUnavailable();
                    operation.Token.ThrowIfCancellationRequested();
                    failureAlarm = MachineAlarm.IoCommunication;
                    if (GetStartMaterialBlock(resumeFastening, resumePlacement) != StartBlockReason.None
                        || _units.PcbPlacement && _pcbPlacement.PcbSecured != heldTarget.HasValue
                        || _units.PcbSupply && supplyHolding != _pcbSupply.PcbSecured)
                        return;

                    if (clearHandoff)
                    {
                        failureAlarm = MachineAlarm.PcbPlacement;
                        await _pcbPlacement.MoveToStandbyAsync(operation.Token);
                        operation.Token.ThrowIfCancellationRequested();
                        if (_pcbPlacement.Lift != StationCylinderState.Up
                            || !MotionServiceBase.IsReadyAndStopped(_pcbPlacement.Motion.Feedback))
                            throw new MotionInterlockException(UiText.Get("Move Placement to standby before Supply."));
                        failureAlarm = MachineAlarm.PcbSupply;
                        if (!_pcbSupply.IsHandoffRestartAllowed)
                            throw new MotionInterlockException(UiText.Get("Check the Supply gripper, rotation and stopped axes before resuming PCB handoff."));
                        if (GetStartMaterialBlock(resumeFastening, resumePlacement) != StartBlockReason.None
                            || _pcbPlacement.PcbSecured)
                            return;
                    }
                    else if (heldTarget is { } target)
                    {
                        _log?.LogInformation("Resuming placement with held PCB: job={Job}, target={Target}, shared={Shared}.",
                            placementJob!.Id, target, sharedPcb);
                        if (sharedPcb)
                        {
                            failureAlarm = MachineAlarm.PcbPlacement;
                            if (!_pcbSupply.IsHoldingAtHandoff || !_pcbPlacement.IsHoldingAtReceive
                                || _pcbPlacement.IsIpmSupportEngaged is not { } engaged)
                                return;
                            if (!engaged)
                                await _pcbPlacement.SetIpmSupportAsync(true, operation.Token);
                            failureAlarm = MachineAlarm.PcbSupply;
                            await _pcbSupply.ReleaseToPlacementAsync(
                                () => _pcbSupply.IsHoldingAtHandoff && _pcbPlacement.IsHoldingAtReceive
                                    && _pcbPlacement.IsIpmSupportEngaged == true, operation.Token);
                        }
                        failureAlarm = MachineAlarm.PcbPlacement;
                        if (_pcbSupply.PcbReleased && !_io.GetOutput(OutputIo.PcbSupplyIpmFixerForward))
                            await _pcbPlacement.LeaveHandoffAsync(target, operation.Token);
                        else if (sharedPcb || !_units.PcbSupply || !_pcbPlacement.IsAtPlacementY(target))
                            throw new MotionInterlockException(UiText.Get("Confirm Supply fixer and gripper release before leaving handoff."));
                        operation.Token.ThrowIfCancellationRequested();
                        if (GetStartMaterialBlock(resumeFastening, resumePlacement) != StartBlockReason.None)
                            return;
                    }

                    ConsumeReworkApproval();
                    operation.Token.ThrowIfCancellationRequested();
                    _state.AutomaticRunning = true;
                    using var cycle = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
                    await RunAutomaticUnitsAsync(cycle, resumeFastening, heldTarget,
                        waitForPlacement: heldTarget is not null && supplyHolding && !sharedPcb,
                        placementStandbyCompleted: clearHandoff);
                }
                finally
                {
                    _pcbPlacement.Changed -= StopWhenOperationBecomesUnavailable;
                    _state.Changed -= StopWhenOperationBecomesUnavailable;
                    _feedback.Sampled -= StopWhenMotionFeedbackBecomesUnavailable;
                    if (_state.AutomaticRunning)
                        _state.AutomaticRunning = false;
                    else
                        ConsumeReworkApproval();
                    _inspectionStation.ClearInspectionRequest();
                    try
                    {
                        StopAndReportFailure();
                        if (_state.PendingStop is { } pending && !_state.IsError)
                            _state.SetError(pending.Alarm, pending.Error);
                    }
                    finally
                    {
                        _state.PendingStop = null;
                    }
                }
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested || _operations.IsShuttingDown)
            {
            }
            catch (Exception exception)
            {
                StopAndReportFailure(_state.IsError ? _state.Alarm : failureAlarm, exception);
            }
            finally
            {
                operation?.Dispose();
            }
        });
    }

    private async Task RunAutomaticUnitsAsync(
        CancellationTokenSource cycle, BackupPlateStation.Job? resumeFastening, HeatSinkSlot? heldTarget,
        bool waitForPlacement, bool placementStandbyCompleted)
    {
        var runningUnits = new List<Task>();
        AutoUnit[] workUnits = [_conveyor, _pcbSupply, _pcbPlacement,
            _fasteningStation, _inspectionStation, _ngConveyor];
        var changed = new AsyncAutoResetEvent();
        void OnFeedbackSampled(MotionGroup group, MotionFeedbackSample sample)
        {
            changed.Set();
        }
        void OnFeederChanged()
        {
            // A sensor edge before RunAsync clears the previous run's alarms is not a new fault.
            if (!_boltFeeder.IsRunning)
                return;
            if (_boltFeeder.PickupEmptyAlarm is { } pickupAlarm)
                RequestMaintenanceStop(MachineAlarm.PickupBoltFeeder, pickupAlarm, cycle);
            if (_boltFeeder.ShootingEmptyAlarm is { } shootingAlarm)
                RequestMaintenanceStop(MachineAlarm.ShootingBoltFeeder, shootingAlarm, cycle);
        }
        void StartSupply()
        {
            runningUnits.Add(ObserveAutomaticUnitAsync(
                MachineAlarm.PcbSupply,
                _pcbSupply.RunAsync(_pcbPlacement, cycle.Token),
                cycle));
        }
        foreach (var unit in workUnits)
        {
            unit.Changed += changed.Set;
            unit.StepChanged += changed.Set;
        }
        _state.Changed += changed.Set;
        _feedback.Sampled += OnFeedbackSampled;
        _boltFeeder.Changed += OnFeederChanged;
        try
        {
            if (!cycle.IsCancellationRequested && _units.PcbSupply && !waitForPlacement)
                StartSupply();

            if (!cycle.IsCancellationRequested)
            {
                runningUnits.Add(ObserveAutomaticUnitAsync(
                    MachineAlarm.PcbPlacement,
                    _pcbPlacement.RunAsync(cycle.Token, heldTarget, placementStandbyCompleted),
                    cycle));
            }

            if (!cycle.IsCancellationRequested
                && (_units.PickupBoltFeeder || _units.ShootingBoltFeeder))
            {
                runningUnits.Add(ObserveAutomaticUnitAsync(
                    _units.ShootingBoltFeeder ? MachineAlarm.ShootingBoltFeeder : MachineAlarm.PickupBoltFeeder,
                    _boltFeeder.RunAsync(cycle.Token),
                    cycle));
            }

            if (!cycle.IsCancellationRequested)
            {
                Guid[]? remainingBolts = null;
                if (resumeFastening is not null)
                {
                    _fasteningStation.Station.RequireCurrentJob(resumeFastening);
                    remainingBolts = RemainingFasteningBolts;
                    _log?.LogInformation("Operator confirmed fastening resume: job={Job}, remaining={Count}.",
                        resumeFastening.Id, remainingBolts.Length);
                }
                if (_units.BoltFastening && !_units.PickupBoltFeeder)
                    _log?.LogInformation(
                        "Pickup bolt feeding is disabled for this run; pickup motion remains active without vacuum ON or bolt detection waits. The motor runs for the configured dry-run duration, then stops without waiting for a fastening result.");
                if (_units.BoltFastening && !_units.ShootingBoltFeeder)
                    _log?.LogInformation(
                        "Shooting bolt feeding is disabled for this run; bolt supply and shooting are skipped. The motor runs for the configured dry-run duration, then stops without waiting for a fastening result.");
                runningUnits.Add(ObserveAutomaticUnitAsync(
                    MachineAlarm.BoltFastening,
                    _fasteningStation.RunAsync(cycle.Token,
                        selectedBolts: remainingBolts, continueAfterSelection: true),
                    cycle));
            }

            if (!cycle.IsCancellationRequested)
            {
                runningUnits.Add(ObserveAutomaticUnitAsync(
                    MachineAlarm.Inspection,
                    _inspectionStation.RunAsync(cycle.Token),
                    cycle));
            }

            if (!cycle.IsCancellationRequested && _units.NgConveyor)
            {
                runningUnits.Add(ObserveAutomaticUnitAsync(
                    MachineAlarm.NgConveyor,
                    _ngConveyor.RunAsync(cycle.Token),
                    cycle));
            }

            // Stations report existing carrier work before the conveyor selects its first transfer.
            if (!cycle.IsCancellationRequested && _units.MainConveyor)
            {
                runningUnits.Add(ObserveAutomaticUnitAsync(
                    MachineAlarm.MainConveyor,
                    _conveyor.RunAsync(cycle.Token),
                    cycle));
            }

            while (!cycle.IsCancellationRequested)
            {
                if (waitForPlacement)
                {
                    if (!_pcbSupply.IsHandoffRestartAllowed)
                    {
                        _state.SetError(MachineAlarm.PcbSupply, new MotionInterlockException(
                            UiText.Get("Check the Supply gripper, rotation and stopped axes before resuming PCB handoff.")));
                        break;
                    }
                    if (_pcbPlacement.Station.Assemblies.Any(item => item.HeatSink == heldTarget && item.IsPlacementCompleted))
                    {
                        waitForPlacement = false;
                        StartSupply();
                    }
                }
                // Existing sequence boundaries exclude startup, travel and cleanup between axis moves.
                if (_state.PendingStop is not null && workUnits.All(unit => !unit.IsRunning || unit.Step is
                    PcbSupplyState.WaitingForCarrier or PcbSupplyState.WaitingForCarrierExit or PcbSupplyState.HandingOff
                    or PcbPlacementState.WaitingForCarrier or PcbPlacementState.MovingToHandoff or PcbPlacementState.Disabled
                    or BoltFasteningState.Waiting or BoltFasteningState.Disabled
                    or InspectionStationState.Waiting or InspectionStationState.WaitingForConveyor
                    or InspectionStationState.WaitingForDestination or InspectionStationState.WaitingForShuttleDown
                    or InspectionStationState.WaitingForBackupDown or InspectionStationState.Disabled
                    or MainConveyorState.WaitingForFrontCarrier or MainConveyorState.WaitingForRearEquipment
                    or MainConveyorState.WaitingForBoltFastening or MainConveyorState.WaitingForPcbPlacement
                    or MainConveyorState.WaitingForInspectionClear or MainConveyorState.WaitingForInspection
                    or MainConveyorState.WaitingForInspectionTransfer
                    or NgConveyorState.WaitingForCarrier or NgConveyorState.WaitingForTransferRelease
                    or NgConveyorState.WaitingForShuttleDown or NgConveyorState.WaitingForShuttleUp
                    or NgConveyorState.WaitingForEjectConfirmation or NgConveyorState.ReadyToEject or NgConveyorState.Full))
                {
                    var ready = StartChecks.All(check => check.Value switch
                    {
                        StartCheckState.Unknown => false,
                        StartCheckState.MaterialRemaining or StartCheckState.UnfinishedCarrier => check.Key switch
                        {
                            StartArea.Placement or StartArea.Station1 => !_pcbPlacement.IsRunning,
                            StartArea.PickupHead or StartArea.ShootingHead or StartArea.Station2 => !_fasteningStation.IsRunning,
                            _ => false,
                        },
                        _ => true,
                    });
                    if (ready && !_io.GetOutput(OutputIo.MainConveyorRun) && !_io.GetOutput(OutputIo.NgConveyorRun)
                        && _feedback.Motions.All(pair => !_units.IsMotionEnabled(pair.Key)
                            || pair.Value.Feedback.IsReady
                                && MotionServiceBase.IsSettled(pair.Value.Feedback, pair.Value.Feedback.Axes)))
                        break;
                }
                await changed.WaitAsync(cycle.Token);
            }
        }
        catch (OperationCanceledException) when (cycle.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _state.SetError(IsMotionFailure(exception) ? MachineAlarm.MotionUnavailable : MachineAlarm.IoCommunication, exception);
        }
        finally
        {
            cycle.Cancel();
            try
            {
                await Task.WhenAll(runningUnits).ConfigureAwait(false);
            }
            finally
            {
                foreach (var unit in workUnits)
                {
                    unit.Changed -= changed.Set;
                    unit.StepChanged -= changed.Set;
                }
                _state.Changed -= changed.Set;
                _feedback.Sampled -= OnFeedbackSampled;
                _boltFeeder.Changed -= OnFeederChanged;
                _conveyor.IsTransferPaused = false;
            }
        }
    }

    private async Task ObserveAutomaticUnitAsync(
        MachineAlarm alarm,
        Task running,
        CancellationTokenSource cycle)
    {
        try
        {
            await running;
            if (!cycle.IsCancellationRequested && !_state.IsError)
            {
                _state.SetError(alarm, new InvalidOperationException(
                    UiText.Format($"Automatic unit {alarm} returned before a stop was requested.")));
            }
        }
        catch (OperationCanceledException) when (cycle.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            var timeout = exception as IoTimeoutException ?? exception.InnerException as IoTimeoutException;
            if (timeout?.Input == InputIo.PickupFeederBoltDetected)
                alarm = MachineAlarm.PickupBoltFeeder;
            else if (timeout?.Input == InputIo.ShootingFeederBoltDetected)
                alarm = MachineAlarm.ShootingBoltFeeder;
            if ((!cycle.IsCancellationRequested || _state.PendingStop is not null)
                && (exception is MaintenanceStopException
                    || exception is IoTimeoutException
                        { Input: InputIo.PickupFeederBoltDetected or InputIo.ShootingFeederBoltDetected }))
            {
                RequestMaintenanceStop(alarm, exception, cycle);
            }
            else if (!_state.IsError)
            {
                // Keep the unit name even when the alarm is classified as MotionUnavailable.
                // SetError records the original exception and its full stack trace.
                _log?.LogError("Automatic unit {Alarm} failed. {Error}", alarm.ToString(), exception.Message);
                _state.SetError(
                    IsMotionFailure(exception) ? MachineAlarm.MotionUnavailable : alarm,
                    exception);
            }
            else
            {
                _log?.LogError(exception,
                    "Automatic unit {UnitAlarm} failed while stopping; existing alarm={Alarm}.",
                    alarm.ToString(), _state.Alarm.ToString());
            }
        }
        finally
        {
            if (_state.PendingStop is null || _state.IsError)
                cycle.Cancel();
        }
    }

    private void RequestMaintenanceStop(
        MachineAlarm alarm, Exception exception, CancellationTokenSource cycle)
    {
        lock (cycle)
        {
            if (!cycle.IsCancellationRequested && _state.PendingStop is null && !_state.IsError)
            {
                _conveyor.IsTransferPaused = true;
                _state.PendingStop = (alarm, exception);
                _log?.LogWarning(exception, "Finishing automatic work for maintenance: {Alarm}.", alarm);
            }
        }
    }

    public bool IsHomeAllowed => _state.Available && IsHomeAllowedFor(_state.FeedbackReadiness, _state.IsRunning);

    public HomeBlockReason HomeBlock => GetHomeBlock();

    internal bool IsManualHomeAllowed(MotionGroup group, MotionAxis? axis = null)
    {
        return _state.Available && !_state.IsRunning && IsHomeAxisReady(group, axis, live: false);
    }

    private bool IsHomeAllowedFor(MotionReadiness motion, bool running)
    {
        return !_operations.IsShuttingDown
            && _state.SafetyReady
            && motion.ServosOn
            && !motion.Faulted
            && _state.ServoMainContactorOn
            && !_state.IsError
            && !running
            && HomeBlock == HomeBlockReason.None;
    }

    internal HomeBlockReason GetHomeBlock(MotionGroup? group = null, bool requireRaised = false)
    {
        if (!_io.IsReady)
            return HomeBlockReason.IoUnavailable;
        if (group is { } motionGroup && !_units.IsMotionEnabled(motionGroup))
            return HomeBlockReason.UnitDisabled;
        if (!_state.ManualMode && !_state.DoorInterlockReady)
            return HomeBlockReason.DoorOpen;
        if ((group is MotionGroup.PcbSupply or MotionGroup.PcbPlacementHandler
            || group is null && PcbHandlersEnabled)
            && _io.GetInput(InputIo.PcbPlacementPcbDetected))
            return HomeBlockReason.PlacementHoldingPcb;
        if (requireRaised
            && (group is MotionGroup.PcbSupply or MotionGroup.PcbPlacementHandler
                || group is null && PcbHandlersEnabled)
            && _pcbPlacement.Lift != StationCylinderState.Up)
            return HomeBlockReason.PlacementNotRaised;
        if (requireRaised
            && (group is MotionGroup.BoltFastening or MotionGroup.BoltFasteningBackup
                || group is null && _units.IsMotionEnabled(MotionGroup.BoltFasteningBackup))
            && !_fasteningStation.IsHorizontalMoveAllowed)
            return HomeBlockReason.FasteningNotRaised;
        if (requireRaised
            && (group == MotionGroup.BoltFasteningBackup
                || group is null && _units.IsMotionEnabled(MotionGroup.BoltFasteningBackup))
            && _fasteningStation.PickupTablePosition != StationCylinderState.Up)
            return HomeBlockReason.FasteningNotRaised;
        if (requireRaised
            && (group == MotionGroup.InspectionGantry || group is null && _units.Inspection)
            && !_inspectionStation.IsRaised)
            return HomeBlockReason.NgPickupNotRaised;
        if ((group == MotionGroup.InspectionGantry || group is null && _units.Inspection)
            && !_inspectionStation.IsBackupLowered)
            return HomeBlockReason.InspectionBackupNotLowered;
        return HomeBlockReason.None;
    }

    private bool IsHomeAxisReady(
        MotionGroup group, MotionAxis? axis = null, bool live = true, bool requireRaised = false)
    {
        if (!_state.ManualMode
            || !_state.SafetyReady
            || !_state.ServoMainContactorOn
            || GetHomeBlock(group, requireRaised) != HomeBlockReason.None)
            return false;

        var motion = _state.GetMotionStatus(group);
        return (live ? motion.Feedback.IsReady : motion.IsFeedbackAvailable)
            && motion.Feedback.Axes.Where(candidate => axis is null || candidate == axis)
                .All(
                    candidate =>
                        (live ? motion.Feedback.GetAxisState(candidate) : motion.Axes[candidate].State)
                            is { ServoOn: true, Alarm: false, Emergency: false });
    }

    internal async Task HomeAsync(
        MotionGroup group,
        CancellationToken cancellationToken,
        MotionAxis? axis = null)
    {
        // Admission and HOME startup read the synchronous SDK before the first asynchronous wait.
        await Task.Run(async () =>
        {
            var activeToken = cancellationToken;
            try
            {
                var homingAxes = false;
                using var operation = BeginManualOperation(
                    () => IsHomeAxisReady(group, axis, requireRaised: homingAxes),
                    cancellationToken);
                if (operation is null)
                    return;
                activeToken = operation.Token;
                if (_state.IsRunningFor(includeOperations: false))
                    return;
                operation.Token.ThrowIfCancellationRequested();
                _state.IsHoming = true;
                try
                {
                    await RaiseCylindersAsync(operation, group);
                    if (group == MotionGroup.BoltFasteningBackup)
                        await _io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, operation.Token);
                    homingAxes = true;
                    if (!IsHomeAxisReady(group, axis, requireRaised: true))
                        return;
                    bool homed;
                    switch (group)
                    {
                        case MotionGroup.PcbSupply:
                            homed = await _pcbSupply.HomeAxisAsync(axis ?? MotionAxis.Z, operation.Token);
                            if (homed && axis is null)
                                homed = await _pcbSupply.HomeHorizontalAsync(operation.Token);
                            break;
                        case MotionGroup.PcbPlacementHandler:
                            homed = await _pcbPlacement.HomeAxisAsync(axis ?? MotionAxis.Z, operation.Token);
                            if (homed && axis is null)
                                homed = await _pcbPlacement.HomeHorizontalAsync(operation.Token);
                            break;
                        case MotionGroup.BoltFastening:
                            homed = await _fasteningStation.HomeAxisAsync(axis ?? MotionAxis.Z, operation.Token);
                            if (homed && axis is null)
                                homed = await _fasteningStation.HomeHorizontalAsync(operation.Token);
                            break;
                        case MotionGroup.InspectionGantry:
                            homed = axis is { } selectedAxis
                                ? await _inspectionStation.HomeAxisAsync(selectedAxis, operation.Token)
                                : await _inspectionStation.HomeHorizontalAsync(operation.Token);
                            break;
                        case MotionGroup.BoltFasteningBackup:
                            homed = await _motions[group].HomeAsync(
                                MotionAxis.Z, _backupSettings.Motion.ZHome.SearchSpeed, operation.Token);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(group));
                    }

                    if (!homed && !operation.Token.IsCancellationRequested)
                        _state.SetError(MachineAlarm.HomeFailed);
                }
                finally
                {
                    _state.IsHoming = false;
                    _state.Refresh();
                }
            }
            catch (OperationCanceledException) when (activeToken.IsCancellationRequested
                || _operations.IsShuttingDown)
            {
            }
            catch (Exception exception)
            {
                ReportManualFailure(MachineAlarm.HomeFailed, exception);
            }
        });
    }

    private async Task RaiseCylindersAsync(
        OperationCancellation.Operation operation, MotionGroup? group = null, bool placementConfirmed = false)
    {
        async Task ObserveRaiseAsync(Task raising, MachineAlarm alarm)
        {
            try
            {
                await raising;
            }
            catch (Exception exception) when (
                exception is not OperationCanceledException || !operation.IsCancellationRequested)
            {
                if (!_state.IsError)
                    _state.SetError(alarm, exception);
                else
                    _log?.LogError(exception,
                        "Cylinder raise {UnitAlarm} failed while stopping; existing alarm={Alarm}.",
                        alarm.ToString(), _state.Alarm.ToString());
                operation.Cancel();
            }
            operation.Token.ThrowIfCancellationRequested();
        }

        operation.Token.ThrowIfCancellationRequested();
        if (group is MotionGroup.PcbSupply or MotionGroup.PcbPlacementHandler
            || group is null && PcbHandlersEnabled)
        {
            // An operator-confirmed placement can still be visible under the lowered head.
            var pcbDetected = _io.GetInput(InputIo.PcbPlacementPcbDetected);
            var raiseIpmFirst = placementConfirmed && _io.GetOutput(OutputIo.PcbPlacementIpmDown)
                && !_io.GetOutput(OutputIo.PcbPlacementVacuumEjector) && !_io.GetInput(InputIo.PcbPlacementVacuumDetected);
            if (raiseIpmFirst)
                await ObserveRaiseAsync(
                    _pcbPlacement.SetIpmDownAsync(false, operation.Token), MachineAlarm.PcbPlacement);
            await ObserveRaiseAsync(
                _pcbPlacement.SetLiftDownAsync(false, operation.Token), MachineAlarm.PcbPlacement);
            if (!raiseIpmFirst && !pcbDetected && !_io.GetInput(InputIo.PcbPlacementPcbDetected))
                await ObserveRaiseAsync(
                    _pcbPlacement.SetIpmDownAsync(false, operation.Token), MachineAlarm.PcbPlacement);
        }
        if (group is MotionGroup.BoltFastening or MotionGroup.BoltFasteningBackup
            || group is null && _units.IsMotionEnabled(MotionGroup.BoltFasteningBackup))
            await ObserveRaiseAsync(_fasteningStation.RaiseCylindersAsync(operation.Token), MachineAlarm.BoltFastening);
        if (group == MotionGroup.InspectionGantry || group is null && _units.Inspection)
            await ObserveRaiseAsync(
                _inspectionStation.SetLiftUpAsync(true, operation.Token), MachineAlarm.NgCarrierTransfer);
        operation.Token.ThrowIfCancellationRequested();
    }

    public async Task HomeAsync(CancellationToken cancellationToken)
    {
        await Task.Run(async () =>
        {
            var failureAlarm = MachineAlarm.MotionUnavailable;
            OperationCancellation.Operation? operation = null;
            try
            {
                operation = _operations.TryBegin(cancellationToken);
                if (operation is null)
                    return;
                cancellationToken = operation.Token;
                if (!IsHomeAllowedFor(_feedback.ReadLiveReadiness(), _state.IsRunningFor(includeOperations: false)))
                    return;
                cancellationToken.ThrowIfCancellationRequested();
                var homingAxes = false;
                var feedbackStartedAt = Stopwatch.GetTimestamp();
                void StopWhenHomeBecomesUnavailable()
                {
                    if (operation.IsCancellationRequested)
                    {
                        return;
                    }

                    try
                    {
                        if (!_io.IsReady
                            || _state.IsError
                            || !_state.SafetyReady
                            || GetHomeBlock(requireRaised: homingAxes) != HomeBlockReason.None)
                        {
                            operation.Cancel();
                            return;
                        }

                        if (!_state.ServoMainContactorOn)
                        {
                            operation.Cancel();
                            _state.SetError(_state.IsError ? _state.Alarm : MachineAlarm.MotionUnavailable);
                        }
                    }
                    catch (Exception exception)
                    {
                        operation.Cancel();
                        _state.SetError(_state.IsError ? _state.Alarm : MachineAlarm.MotionUnavailable, exception);
                    }
                }

                void StopWhenHomeMotionBecomesUnavailable(MotionGroup group, MotionFeedbackSample sample)
                {
                    if (operation.IsCancellationRequested
                        || sample.StartedAt < feedbackStartedAt
                        || !sample.Enabled
                        || !_units.IsMotionEnabled(group))
                        return;
                    // Unhomed is expected during HOME; unavailable feedback, servo loss and faults are not.
                    if (sample.IoReady && sample.ReadError is null
                        && sample.Readiness.ServosOn && !sample.Readiness.Faulted)
                        return;
                    try
                    {
                        _state.SetError(_state.IsError ? _state.Alarm
                            : sample.IoReady ? MachineAlarm.MotionUnavailable : MachineAlarm.IoCommunication,
                            sample.ReadError ?? new InvalidOperationException(
                                UiText.Format($"Motion feedback {group} became unavailable during HOME: servosOn={sample.Readiness.ServosOn}, faulted={sample.Readiness.Faulted}.")));
                    }
                    finally
                    {
                        operation.Cancel();
                    }
                }

                _state.Changed += StopWhenHomeBecomesUnavailable;
                _feedback.Sampled += StopWhenHomeMotionBecomesUnavailable;
                try
                {
                    failureAlarm = MachineAlarm.HomeFailed;
                    _state.IsHoming = true;
                    await RaiseCylindersAsync(operation);
                    if (_units.IsMotionEnabled(MotionGroup.BoltFasteningBackup))
                        await _io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, cancellationToken);
                    homingAxes = true;
                    StopWhenHomeBecomesUnavailable();
                    cancellationToken.ThrowIfCancellationRequested();
                    // Verify again after cylinder preparation, before issuing the first HOME.
                    failureAlarm = MachineAlarm.MotionUnavailable;
                    var motion = _feedback.ReadLiveReadiness();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (motion.Faulted || !motion.ServosOn)
                    {
                        _state.SetError(MachineAlarm.MotionUnavailable);
                        return;
                    }
                    failureAlarm = MachineAlarm.HomeFailed;
                    if (_units.PcbPlacement)
                    {
                        // Avoid interference: home Placement Y, Z, then X before any other unit starts.
                        await CheckHomeAsync(
                            _pcbPlacement.HomeAxisAsync(MotionAxis.Y, cancellationToken), cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        await CheckHomeAsync(
                            _pcbPlacement.HomeAxisAsync(MotionAxis.Z, cancellationToken), cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        await CheckHomeAsync(
                            _pcbPlacement.HomeAxisAsync(MotionAxis.X, cancellationToken), cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    await Task.WhenAll(
                        _units.PcbSupply
                            ? CheckHomeAsync(
                                _pcbSupply.HomeAxisAsync(MotionAxis.Z, cancellationToken), cancellationToken)
                            : Task.CompletedTask,
                        _units.BoltFastening
                            ? CheckHomeAsync(
                                _fasteningStation.HomeAxisAsync(MotionAxis.Z, cancellationToken), cancellationToken)
                            : Task.CompletedTask);
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.WhenAll(
                        _units.PcbSupply
                            ? CheckHomeAsync(_pcbSupply.HomeHorizontalAsync(cancellationToken), cancellationToken)
                            : Task.CompletedTask,
                        _units.BoltFastening
                            ? CheckHomeAsync(_fasteningStation.HomeHorizontalAsync(cancellationToken), cancellationToken)
                            : Task.CompletedTask,
                        _units.Inspection
                            ? CheckHomeAsync(_inspectionStation.HomeHorizontalAsync(cancellationToken), cancellationToken)
                            : Task.CompletedTask);
                    if (_units.IsMotionEnabled(MotionGroup.BoltFasteningBackup))
                        await CheckHomeAsync(_motions[MotionGroup.BoltFasteningBackup].HomeAsync(
                            MotionAxis.Z, _backupSettings.Motion.ZHome.SearchSpeed, cancellationToken), cancellationToken);
                }
                finally
                {
                    _state.Changed -= StopWhenHomeBecomesUnavailable;
                    _feedback.Sampled -= StopWhenHomeMotionBecomesUnavailable;
                    _state.IsHoming = false;
                    _state.Refresh();
                }
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested || _operations.IsShuttingDown)
            {
            }
            catch (Exception exception)
            {
                StopAndReportFailure(_state.IsError ? _state.Alarm : failureAlarm, exception);
            }
            finally
            {
                operation?.Dispose();
            }
        });
    }

    private async Task CheckHomeAsync(Task<bool> homing, CancellationToken cancellationToken)
    {
        try
        {
            if (!await homing && !cancellationToken.IsCancellationRequested)
                _state.SetError(MachineAlarm.HomeFailed);
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _state.SetError(_state.IsError ? _state.Alarm : MachineAlarm.HomeFailed, exception);
            throw;
        }
    }

    public bool IsUseAdcProtocolAllowed => AdcProtocolAvailable && !_state.IsRunning;

    public bool AdcProtocolAvailable => !_operations.IsShuttingDown && _state.ManualMode && _state.SafetyReady;

    internal bool IsManualMotionReady(MotionGroup group, bool live = true)
    {
        return _state.ManualMode && IsSetupMotionReady(group, live);
    }

    private bool IsSetupMotionReady(MotionGroup group, bool live = true)
    {
        if (_operations.IsShuttingDown
            || !_io.IsReady
            || !_state.DoorInterlockReady
            || !_state.SafetyReady
            || !_units.IsMotionEnabled(group))
            return false;
        var motion = _state.GetMotionStatus(group);
        return (!live || motion.Feedback.IsReady)
            && motion.Feedback.Axes.All(
                axis =>
                    (live ? motion.Feedback.GetAxisState(axis) : motion.Axes[axis].State)
                        is { Homed: true, ServoOn: true, Alarm: false, Emergency: false });
    }

    internal MachineAlarm GetMotionAlarm(MotionGroup group)
    {
        switch (group)
        {
            case MotionGroup.PcbSupply:
                return MachineAlarm.PcbSupply;
            case MotionGroup.PcbPlacementHandler:
                return MachineAlarm.PcbPlacement;
            case MotionGroup.BoltFastening or MotionGroup.BoltFasteningBackup:
                return MachineAlarm.BoltFastening;
            case MotionGroup.InspectionGantry:
                return MachineAlarm.Inspection;
            default:
                throw new ArgumentOutOfRangeException(nameof(group));
        }
    }

    // Acquires ownership and watches availability. The caller executes the device command.
    internal OperationCancellation.Operation? BeginManualOperation(
        Func<bool> available,
        CancellationToken cancellationToken,
        CancellationToken viewCancellation = default)
    {
        var operation = _operations.TryBegin(cancellationToken, viewCancellation);
        if (operation is null)
            return null;

        void StopWhenUnavailable()
        {
            try
            {
                if (!operation.IsCancellationRequested && !available())
                    operation.Cancel();
            }
            catch (Exception exception) when (IsDeviceFailure(exception))
            {
                // Reporting the alarm publishes another state change. Stop observing first.
                _state.Changed -= StopWhenUnavailable;
                StopAndReportFailure(_state.IsError ? _state.Alarm
                    : IsMotionFailure(exception) ? MachineAlarm.MotionUnavailable : MachineAlarm.IoCommunication,
                    exception);
            }
        }

        _state.Changed += StopWhenUnavailable;
        operation.Disposed += () => _state.Changed -= StopWhenUnavailable;
        try
        {
            // Admission failures belong to the command caller; later failures arrive on
            // the feedback publisher and must stop the operation without escaping there.
            if (!available())
                operation.Cancel();
            return operation;
        }
        catch
        {
            operation.Dispose();
            throw;
        }
    }

    internal static bool IsDeviceFailure(Exception exception)
    {
        return exception is IOException or MotionException or MotionInterlockException or IoTimeoutException
            || exception is AggregateException aggregate
                && aggregate.Flatten().InnerExceptions.Any(
                    error => error is IOException or MotionException or MotionInterlockException or IoTimeoutException);
    }

    internal void ReportManualFailure(MachineAlarm alarm, Exception exception)
    {
        if (_state.IsError)
            alarm = _state.Alarm;
        else if (IsMotionFailure(exception) && alarm != MachineAlarm.HomeFailed)
            alarm = MachineAlarm.MotionUnavailable;

        if (exception is IoTimeoutException)
            _state.SetError(alarm, exception);
        else
            StopAndReportFailure(alarm, exception);
    }

    internal bool IsSetServoAllowed(MotionGroup group)
    {
        return _units.IsMotionEnabled(group)
            && _state.Available
            && _state.ManualMode
            && _state.SafetyReady
            && !_state.IsRunning
            && _state.GetMotionStatus(group).Axes.Values.All(axis => axis.State is not null);
    }

    internal void ToggleServo(MotionGroup group, MotionAxis axis)
    {
        try
        {
            using var operation = _operations.TryBegin();
            if (operation is null)
                return;
            if (!_units.IsMotionEnabled(group)
                || !_state.ManualMode
                || !_state.SafetyReady
                || _state.IsRunningFor(includeOperations: false)
                || !_state.GetMotionStatus(group).Feedback.IsReady)
                return;
            var on = !_state.GetMotionStatus(group).Feedback.GetAxisState(axis).ServoOn;
            if (operation.IsCancellationRequested)
                return;
            _motions[group].SetServo(axis, on);
        }
        catch (OperationCanceledException) when (_operations.IsShuttingDown)
        {
        }
        catch (Exception exception)
        {
            _state.SetError(_state.IsError ? _state.Alarm : MachineAlarm.MotionUnavailable, exception);
            _operations.Cancel();
        }
    }

    internal OperationCancellation.Operation BeginAdcProtocol(CancellationToken cancellationToken)
    {
        var operation = BeginManualOperation(() => AdcProtocolAvailable, cancellationToken);
        if (operation is null)
            throw new InvalidOperationException(UiText.Get("Another machine operation acquired control before ADC diagnostics started."));
        try
        {
            if (!AdcProtocolAvailable || _state.IsRunningFor(includeOperations: false))
                throw new InvalidOperationException(UiText.Get("ADC diagnostics require an idle machine in manual mode."));

            operation.Token.ThrowIfCancellationRequested();
            return operation;
        }
        catch
        {
            operation.Dispose();
            throw;
        }
    }

    internal void EnsureBoltTestAvailable()
    {
        if (!AdcProtocolAvailable)
        {
            throw new InvalidOperationException(UiText.Get("Bolt testing requires safe manual mode."));
        }

    }

    public bool IsResetAllowed => IsResetAllowedFor(_state.IsRunning, out _);

    public bool IsResetting => !_resetTask.IsCompleted;

    private bool IsResetAllowedFor(bool running, out bool recoverMachine)
    {
        recoverMachine = false;
        if (_operations.IsShuttingDown || _feedback.Failure is not null || running)
            return false;
        if (_state.Alarm != MachineAlarm.IoCommunication
            && (!_state.SafetyReady || !(_state.ManualMode || _state.DoorInterlockReady)))
            return false;

        // A controller alarm can remain active without a machine alarm.
        recoverMachine = _state.IsError || _feedback.ReadError is not null;
        if (!recoverMachine)
        {
            var motion = _state.FeedbackReadiness;
            recoverMachine = motion.Faulted || !motion.ServosOn || !_state.ServoMainContactorOn;
        }
        return recoverMachine || _units.BoltFastening;
    }

    public async Task ResetAsync()
    {
        PcbHistory.SaveError = null;
        Task resetTask;
        lock (_resetGate)
        {
            // Claim the request before scheduling device work so repeated inputs are ignored.
            if (!_resetTask.IsCompleted)
                return;
            resetTask = _resetTask = Task.Run(ResetHardwareAsync);
        }
        try
        {
            PropertyChanged?.Invoke(this, new(nameof(IsResetting)));
            await resetTask;
        }
        catch (OperationCanceledException exception) when (
            exception.CancellationToken.IsCancellationRequested || _operations.IsShuttingDown)
        {
            _log?.LogInformation("Machine RESET cancelled.");
        }
        catch (Exception exception)
        {
            // A disconnected controller cannot accept cleanup writes; keep its original failure.
            if (_io.IsReady)
                StopAndReportFailure(MachineAlarm.IoCommunication, exception);
            else
                _state.SetError(MachineAlarm.IoCommunication, exception);
        }
        finally
        {
            PropertyChanged?.Invoke(this, new(nameof(IsResetting)));
        }
    }

    private async Task ResetHardwareAsync()
    {
        SilenceBuzzer();
        var waitForCleanup = _state.IsError && _operations.HasActiveOperations
            && !_operations.IsShuttingDown && _feedback.Failure is null;
        if (waitForCleanup)
            _log?.LogInformation("Machine RESET: waiting for stopped operation cleanup to finish.");

        using var operation = waitForCleanup
            ? await _operations.TryBeginAfterIdleAsync()
            : _operations.TryBegin();
        if (operation is null)
            return;
        // Button availability uses acquired feedback; RESET must recheck the run outputs.
        // Disconnected I/O is initialized below without trying to read it first.
        if (!IsResetAllowedFor(_state.IsRunningFor(includeOperations: false), out var recoverMachine))
        {
            _log?.LogInformation("Machine RESET: hardware recovery conditions are not satisfied after the stop check.");
            return;
        }
        operation.Token.ThrowIfCancellationRequested();
        _log?.LogInformation("Machine RESET started. Full recovery={FullRecovery}.", recoverMachine);

        var alarm = MachineAlarm.None;
        var failures = new List<Exception>();
        void RecordFailure(MachineAlarm deviceAlarm, string device, Exception exception)
        {
            _log?.LogError(exception, "{Device} reset failed.", device);
            if (alarm == MachineAlarm.None)
            {
                alarm = deviceAlarm;
            }

            failures.Add(exception);
        }

        if (recoverMachine)
        {
            await InitializeIoAsync(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (!_state.SafetyReady || !_state.ManualMode && !_state.DoorInterlockReady)
                return;

            foreach (var group in Enum.GetValues<MotionGroup>())
            {
                operation.Token.ThrowIfCancellationRequested();
                if (!_units.IsMotionEnabled(group))
                    continue;

                try
                {
                    var motion = _motions[group];
                    motion.Initialize();
                    operation.Token.ThrowIfCancellationRequested();
                    await motion.ResetAsync(operation.Token);
                    foreach (var axis in motion.Axes)
                    {
                        operation.Token.ThrowIfCancellationRequested();
                        motion.SetServo(axis, true);
                    }
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException || !operation.Token.IsCancellationRequested)
                {
                    RecordFailure(MachineAlarm.MotionUnavailable, group.ToString(), exception);
                }
            }

            operation.Token.ThrowIfCancellationRequested();
            if (_units.Inspection)
            {
                try
                {
                    await _inspectionStation.InitializeVisionAsync(operation.Token);
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException || !operation.Token.IsCancellationRequested)
                {
                    RecordFailure(MachineAlarm.Inspection, "Vision / lighting", exception);
                }
            }
        }

        operation.Token.ThrowIfCancellationRequested();
        if (_units.BoltFastening)
        {
            try
            {
                await _fasteningStation.ResetHeadsAsync(operation.Token);
            }
            catch (Exception exception) when (
                exception is not OperationCanceledException || !operation.Token.IsCancellationRequested)
            {
                RecordFailure(MachineAlarm.BoltFastening, "Bolt controllers", exception);
            }
        }

        operation.Token.ThrowIfCancellationRequested();
        if (recoverMachine)
        {
            try
            {
                var motion = _feedback.ReadLiveReadiness();
                operation.Token.ThrowIfCancellationRequested();
                if (motion.Faulted || !motion.ServosOn)
                    throw new InvalidOperationException(
                        UiText.Format($"Motion reset is not confirmed by hardware feedback: faulted={motion.Faulted}, servosOn={motion.ServosOn}."));
            }
            catch (Exception exception) when (
                exception is not OperationCanceledException || !operation.Token.IsCancellationRequested)
            {
                RecordFailure(MachineAlarm.MotionUnavailable, "Motion feedback", exception);
            }
        }
        if (failures.Count > 0)
        {
            _state.SetError(alarm, failures.Count == 1 ? failures[0] : new AggregateException(failures));
            return;
        }

        if (recoverMachine)
            _state.ClearError();
        _state.Refresh();
        _log?.LogInformation("Machine RESET completed.");
    }

    internal void SilenceBuzzer()
    {
        UpdateMachineIndicators(silenceBuzzer: true);
    }

    // Called when alarm/run/motion readiness/NG state changes, not on every display refresh or sample.
    private void UpdateMachineIndicators(bool silenceBuzzer = false)
    {
        if (!_io.IsReady)
            return;

        // Idle axes can report a fault without a running sequence latching a machine alarm.
        var alarm = _state.Alarm;
        if (alarm == MachineAlarm.None && _state.FeedbackReadiness.Faulted)
            alarm = MachineAlarm.MotionUnavailable;
        _indicatorNotifications.Enqueue((
            alarm, _state.AutomaticRunning,
            _ngConveyor.AlarmRequired, _ngConveyor.IsEjectionPending, silenceBuzzer));
        do
        {
            if (Interlocked.CompareExchange(ref _indicatorWriterActive, 1, 0) != 0)
                return;
            try
            {
                while (_indicatorNotifications.TryDequeue(out var request))
                {
                    if (!_io.IsReady)
                        continue;
                    if (request.SilenceBuzzer)
                    {
                        _io.SetOutput(OutputIo.Buzzer, false);
                        continue;
                    }
                    var notification = (request.Alarm, request.Running, request.NgAlarm, request.NgEjectionPending);
                    var previous = _lastIndicatorNotification;
                    if (previous == notification)
                        continue;

                    var attention = notification.Alarm != MachineAlarm.None
                        || notification.NgAlarm || notification.NgEjectionPending;
                    var newAlarm = notification.Alarm != MachineAlarm.None
                            && notification.Alarm != previous?.Alarm
                        || notification.NgAlarm && !notification.NgEjectionPending
                            && (previous?.NgAlarm != true || previous?.NgEjectionPending == true);

                    _io.SetOutput(OutputIo.TowerLampGreen, notification.Running && !attention);
                    _io.SetOutput(OutputIo.TowerLampYellow, !notification.Running && !attention);
                    _io.SetOutput(OutputIo.TowerLampRed, attention);
                    // EJECT acknowledges the NG alert. Passing sensors during removal must
                    // not sound it again; independent machine faults still sound normally.
                    if (!attention || newAlarm
                        || notification.NgEjectionPending && notification.Alarm == MachineAlarm.None)
                        _io.SetOutput(OutputIo.Buzzer, newAlarm);

                    _lastIndicatorNotification = notification;
                }
            }
            catch (IOException exception)
            {
                _log?.LogError(exception, "Machine indicator output update failed.");
            }
            finally
            {
                Volatile.Write(ref _indicatorWriterActive, 0);
            }
        }
        while (!_indicatorNotifications.IsEmpty);
    }

    // OUTPUTS writes just the selected logical output. Feedback is display-only;
    // it does not start a conveyor sequence, move an axis, or wait for a cylinder.
    internal OutputBlockReason ToggleDiagnosticOutput(OutputIo signal)
    {
        try
        {
            if (_operations.IsShuttingDown)
                return OutputBlockReason.ShuttingDown;
            using var operation = _operations.Link();
            var block = ManualOutputSafetyBlock;
            if (block != OutputBlockReason.None)
            {
                _log?.LogInformation("Direct output {Signal} ignored: [{Block}] {Description}",
                    signal.ToString(), block.ToString(), block.GetDescription());
                return block;
            }

            var value = !_io.GetOutput(signal);
            operation.Token.ThrowIfCancellationRequested();
            if (value && IsInspectionXyStopRequired(signal)
                && !MotionServiceBase.IsReadyAndStopped(_motions[MotionGroup.InspectionGantry]))
                return OutputBlockReason.InspectionXyNotStopped;
            _io.SetOutput(signal, value);
            _log?.LogInformation("Direct output {Signal}: {Value}; alarm={Alarm}.",
                signal.ToString(), value ? "ON" : "OFF", _state.Alarm.ToString());
            _state.Refresh();
            return OutputBlockReason.None;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _state.SetError(MachineAlarm.IoCommunication, exception);
            _operations.Cancel();
            throw;
        }
    }

    // Shared minimum conditions for direct I/O and manual conveyor runs.
    private OutputBlockReason ManualOutputSafetyBlock
    {
        get
        {
            if (_operations.IsShuttingDown)
                return OutputBlockReason.ShuttingDown;
            if (!_io.IsReady)
                return OutputBlockReason.IoUnavailable;
            if (!_state.ManualMode)
                return OutputBlockReason.AutoMode;
            if (!_state.EmergencyStopReleased)
                return OutputBlockReason.EmergencyStop;
            return OutputBlockReason.None;
        }
    }

    internal async Task StopManualConveyorAsync(OutputIo signal)
    {
        await Task.Run(() =>
        {
            try
            {
                if (signal == OutputIo.MainConveyorRun)
                    _conveyor.Stop();
                else if (signal == OutputIo.NgConveyorRun)
                    _ngConveyor.Stop();
                else
                    throw new ArgumentOutOfRangeException(nameof(signal));
            }
            catch (Exception exception)
            {
                _state.SetError(_state.IsError ? _state.Alarm : MachineAlarm.IoCommunication, exception);
                _operations.Cancel();
            }
        });
    }

    internal async Task<OutputBlockReason> RunManualConveyorAsync(
        OutputIo signal,
        CancellationToken cancellationToken)
    {
        OperationCancellation.Operation? operation;
        try
        {
            operation = _operations.TryBegin(cancellationToken);
            if (operation is null)
                return OutputBlockReason.Busy;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _state.SetError(MachineAlarm.IoCommunication, exception);
            _operations.Cancel();
            throw;
        }

        var stopReason = OutputBlockReason.None;
        Exception? failure = null;
        using (operation)
        {
            var outputStarted = false;

            void StopWhenUnavailable()
            {
                if (operation.IsCancellationRequested)
                    return;
                try
                {
                    var reason = ManualOutputSafetyBlock;
                    if (reason != OutputBlockReason.None)
                    {
                        stopReason = reason;
                        operation.Cancel();
                        _log?.LogInformation("Manual conveyor {Signal} {Action}: [{Reason}] {Description}",
                            signal.ToString(), outputStarted ? "stopped" : "ignored",
                            reason.ToString(), reason.GetDescription());
                    }
                }
                catch (Exception exception)
                {
                    // This callback runs on the I/O worker. Cancel without stopping its scan.
                    Interlocked.CompareExchange(ref failure, exception, null);
                    _log?.LogError(exception, "Manual conveyor {Signal}: interlock feedback could not be read.", signal.ToString());
                    operation.Cancel();
                }
            }

            void OnOutputChanged(OutputIo output, bool on)
            {
                // OFF from OUTPUTS must release the Manual operation too.
                if (outputStarted && output == signal && !on)
                    operation.Cancel();
            }

            _state.Changed += StopWhenUnavailable;
            _io.OutputChanged += OnOutputChanged;
            var motorRun = Task.CompletedTask;
            try
            {
                StopWhenUnavailable();
                operation.Token.ThrowIfCancellationRequested();
                _log?.LogInformation("Manual conveyor {Signal}: ON, forward; alarm={Alarm}.", signal.ToString(), _state.Alarm.ToString());
                if (signal == OutputIo.MainConveyorRun)
                {
                    motorRun = _conveyor.RunMotorAsync(operation.Token);
                }
                else if (signal == OutputIo.NgConveyorRun)
                {
                    motorRun = _ngConveyor.RunMotorAsync(operation.Token);
                }
                else
                {
                    throw new ArgumentOutOfRangeException(nameof(signal));
                }

                outputStarted = true;
                // NG checks its RUN output after the speed and direction delay.
                if (signal == OutputIo.MainConveyorRun && !_io.GetOutput(signal))
                    operation.Cancel();
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            // A read failure after starting must still cancel and await the device's cleanup.
            try
            {
                if (failure is not null && !operation.IsCancellationRequested)
                    operation.Cancel();
            }
            catch (Exception exception)
            {
                failure = new AggregateException(failure!, exception);
            }

            try
            {
                await motorRun.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                failure = failure is null ? exception : new AggregateException(failure, exception);
            }
            finally
            {
                _state.Changed -= StopWhenUnavailable;
                _io.OutputChanged -= OnOutputChanged;
            }

            if (failure is null && outputStarted)
                _log?.LogInformation("Manual conveyor {Signal}: OFF.", signal.ToString());
        }

        if (failure is not null)
        {
            if (failure is not OperationCanceledException)
            {
                _state.SetError(_state.IsError ? _state.Alarm : MachineAlarm.IoCommunication, failure);
                _operations.Cancel();
            }
            ExceptionDispatchInfo.Throw(failure);
        }

        return stopReason;
    }

    private bool IsProductionIdleForSetup => !_state.AutomaticRunning && !_state.IsHoming && !_state.BoltTestRunning
        && !_io.GetOutput(OutputIo.MainConveyorRun) && !_io.GetOutput(OutputIo.NgConveyorRun);

    public async Task<bool> MoveToStandbyAsync(CancellationToken cancellationToken, MotionGroup? selectedGroup = null)
    {
        var groups = Enum.GetValues<MotionGroup>()
            .Where(group => group != MotionGroup.BoltFasteningBackup
                && _units.IsMotionEnabled(group) && (selectedGroup is null || selectedGroup == group)).ToArray();
        var activeToken = cancellationToken;
        var alarm = MachineAlarm.MotionUnavailable;
        string? materialBlock = null;
        string? ReadMaterialBlock()
        {
            if (groups.Contains(MotionGroup.PcbSupply))
            {
                if (_pcbSupply.Pcb != PcbSupplyPcbState.None && _pcbSupply.Gripper != PcbSupplyCylinderState.Backward)
                    return UiText.Get("Supply is holding a PCB. Support and release it before moving all stations to standby.");
                if (selectedGroup == MotionGroup.PcbSupply && _units.PcbPlacement && !_pcbPlacement.IsAtStandby)
                    return UiText.Get("Move Placement to standby before Supply.");
            }
            if (groups.Contains(MotionGroup.PcbPlacementHandler) && _io.GetInput(InputIo.PcbPlacementVacuumDetected))
                return UiText.Get("Release Placement vacuum before moving to standby.");
            if (groups.Contains(MotionGroup.InspectionGantry) && (_inspectionStation.IsTransferPending
                || _inspectionStation.Gripper != NgTransferGripperState.Open))
                return UiText.Get("Finish or release the NG carrier transfer and confirm the gripper is open before standby.");
            if (groups.Contains(MotionGroup.InspectionGantry) && !_inspectionStation.IsBackupLowered)
                return UiText.Get("Lower the S3 backup before XY movement");
            return null;
        }
        try
        {
            using var operation = BeginManualOperation(
                () => _state.Available && _state.DoorInterlockReady && _state.SafetyReady
                    && IsProductionIdleForSetup
                    && groups.All(group => IsSetupMotionReady(group)),
                cancellationToken);
            if (operation is null)
                return false;
            activeToken = operation.Token;
            if (activeToken.IsCancellationRequested || groups.Length == 0
                || _state.IsRunningFor(includeOperations: false)
                || groups.Any(group => _motions[group].Axes.Any(axis => _motions[group].GetAxisState(axis).InMotion)))
                throw new InvalidOperationException(UiText.Get("Stop the machine and HOME all enabled axes before standby."));
            materialBlock = ReadMaterialBlock();
            if (materialBlock is not null)
                throw new InvalidOperationException(materialBlock);
            if (groups.Contains(MotionGroup.PcbSupply) && _pcbSupply.Rotation == PcbSupplyRotationState.Between)
                throw new InvalidOperationException(UiText.Get("Confirm Supply rotation feedback before moving to the handoff position."));

            void CheckMaterial(InputIo input, bool value)
            {
                if (!_io.IsReady)
                {
                    operation.Cancel();
                    return;
                }
                materialBlock ??= ReadMaterialBlock();
                if (materialBlock is not null)
                    operation.Cancel();
            }

            _io.InputChanged += CheckMaterial;
            try
            {
                CheckMaterial(default, false);
                activeToken.ThrowIfCancellationRequested();
                // Clear Placement from the shared handoff before Supply returns through it.
                if (groups.Contains(MotionGroup.PcbPlacementHandler))
                {
                    alarm = MachineAlarm.PcbPlacement;
                    _log?.LogInformation("START standby: Placement.");
                    await _pcbPlacement.MoveToStandbyAsync(activeToken);
                }
                if (groups.Contains(MotionGroup.PcbSupply))
                {
                    alarm = MachineAlarm.PcbSupply;
                    _log?.LogInformation("START standby: Supply.");
                    await _pcbSupply.MoveToStandbyAsync(activeToken);
                }
                if (groups.Contains(MotionGroup.BoltFastening))
                {
                    alarm = MachineAlarm.BoltFastening;
                    _log?.LogInformation("START standby: Fastening.");
                    await _fasteningStation.MoveToStandbyAsync(activeToken);
                }
                if (groups.Contains(MotionGroup.InspectionGantry))
                {
                    alarm = MachineAlarm.Inspection;
                    _log?.LogInformation("START standby: Inspection.");
                    await _inspectionStation.SetLiftUpAsync(true, activeToken);
                    await _inspectionStation.MoveToWaitingPositionAsync(activeToken);
                }
                activeToken.ThrowIfCancellationRequested();
                _log?.LogInformation("START standby completed: {Stations}.", string.Join(", ", groups));
                return true;
            }
            finally
            {
                _io.InputChanged -= CheckMaterial;
            }
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested || _operations.IsShuttingDown)
        {
            if (materialBlock is not null)
                throw new InvalidOperationException(materialBlock);
            return false;
        }
        catch (Exception exception) when (IsDeviceFailure(exception))
        {
            ReportManualFailure(alarm, exception);
            throw;
        }
    }

    public async Task<bool> PrepareStartAreaAsync(
        StartArea area, StartPreparationAction action, CancellationToken cancellationToken)
    {
        if (action == StartPreparationAction.MoveToStandby)
        {
            var group = area switch
            {
                StartArea.Supply => MotionGroup.PcbSupply,
                StartArea.Placement or StartArea.Station1 => MotionGroup.PcbPlacementHandler,
                StartArea.PickupHead or StartArea.ShootingHead or StartArea.Station2 => MotionGroup.BoltFastening,
                StartArea.Station3 => MotionGroup.InspectionGantry,
                _ => throw new ArgumentOutOfRangeException(nameof(area)),
            };
            return await MoveToStandbyAsync(cancellationToken, group);
        }
        var motion = area switch
        {
            StartArea.Supply => _pcbSupply.Motion.Feedback,
            StartArea.Placement or StartArea.Station1 => _pcbPlacement.Motion.Feedback,
            StartArea.PickupHead or StartArea.ShootingHead or StartArea.Station2 => _fasteningStation.Motion.Feedback,
            StartArea.Station3 => _inspectionStation.Motion.Feedback,
            _ => throw new ArgumentOutOfRangeException(nameof(area)),
        };
        bool IsPreparationAllowed()
        {
            if (!_state.Available || !_state.DoorInterlockReady || !_state.SafetyReady)
                return false;
            switch (action)
            {
                case StartPreparationAction.MoveToRotationPosition:
                    return area == StartArea.Supply && IsSetupMotionReady(MotionGroup.PcbSupply)
                        && IsProductionIdleForSetup;
                case StartPreparationAction.MoveBackupToTransfer or StartPreparationAction.MoveBackupToFastening:
                    if (area != StartArea.Station2 || !IsSetupMotionReady(MotionGroup.BoltFasteningBackup)
                        || !IsProductionIdleForSetup)
                        return false;
                    break;
                default:
                    if (_state.IsRunningFor(includeOperations: false))
                        return false;
                    break;
            }
            return motion.IsReady && motion.Axes.All(axis => !motion.GetAxisState(axis).InMotion);
        }
        var activeToken = cancellationToken;
        try
        {
            using var operation = BeginManualOperation(IsPreparationAllowed, cancellationToken);
            if (operation is null)
                return false;
            activeToken = operation.Token;
            activeToken.ThrowIfCancellationRequested();
            if ((action is StartPreparationAction.MoveToRotationPosition or StartPreparationAction.MoveBackupToTransfer
                    or StartPreparationAction.MoveBackupToFastening) && _state.IsRunningFor(includeOperations: false))
                return false;
            _log?.LogInformation("START preparation: {Area}, {Action} started.", area, action);
            switch (action)
            {
                case StartPreparationAction.MoveToRotationPosition:
                    await _pcbSupply.MoveToRotationPositionAsync(activeToken);
                    break;
                case StartPreparationAction.RotateAndReleaseGripper:
                    if (area != StartArea.Supply || !_pcbSupply.IsRotateAndReleaseAllowed)
                        return false;
                    await _pcbSupply.SetTeachingRotationAsync(true, activeToken);
                    activeToken.ThrowIfCancellationRequested();
                    _io.SetOutput(OutputIo.PcbSupplyIpmFixerForward, false);
                    await _io.SetOutputAndWaitAsync(OutputIo.PcbSupplyGripperClosed, false, activeToken);
                    break;
                case StartPreparationAction.ReleaseMaterial:
                    switch (area)
                    {
                        case StartArea.Supply:
                            activeToken.ThrowIfCancellationRequested();
                            _io.SetOutput(OutputIo.PcbSupplyIpmFixerForward, false);
                            await _io.SetOutputAndWaitAsync(OutputIo.PcbSupplyGripperClosed, false, activeToken);
                            break;
                        case StartArea.Placement or StartArea.Station1:
                            await _pcbPlacement.SetVacuumAsync(false, activeToken);
                            break;
                        case StartArea.PickupHead:
                            await _fasteningStation.SetVacuumAsync(FasteningHead.Pickup, false, activeToken);
                            break;
                        case StartArea.ShootingHead or StartArea.Station2:
                            activeToken.ThrowIfCancellationRequested();
                            _io.SetOutput(OutputIo.ShootBolt, false);
                            await _fasteningStation.SetVacuumAsync(FasteningHead.Shooting, false, activeToken);
                            await _io.WaitForInputAsync(InputIo.ShootingHeadVacuumDetected, false, activeToken, requireCurrent: true);
                            if (area == StartArea.Station2)
                                await _fasteningStation.SetVacuumAsync(FasteningHead.Pickup, false, activeToken);
                            break;
                        case StartArea.Station3:
                            await _inspectionStation.SetGripperOpenAsync(true, activeToken);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(area));
                    }
                    break;
                case StartPreparationAction.RaiseTooling:
                    await RaiseStartToolingAsync(area, activeToken);
                    break;
                case StartPreparationAction.MoveBackupToTransfer or StartPreparationAction.MoveBackupToFastening:
                    if (area != StartArea.Station2)
                        throw new ArgumentOutOfRangeException(nameof(area));
                    await RaiseStartToolingAsync(area, activeToken);
                    await _fasteningStation.Station.SetBackupPlateUpAsync(
                        action == StartPreparationAction.MoveBackupToFastening, activeToken);
                    break;
                case StartPreparationAction.ToggleCarrierSupport or StartPreparationAction.ToggleStopper:
                    var station = area switch
                    {
                        StartArea.Station1 => _pcbPlacement.Station,
                        StartArea.Station2 => _fasteningStation.Station,
                        StartArea.Station3 => _inspectionStation.Station,
                        _ => throw new ArgumentOutOfRangeException(nameof(area)),
                    };
                    await RaiseStartToolingAsync(area, activeToken);
                    var support = action == StartPreparationAction.ToggleCarrierSupport;
                    var position = support ? station.BackupPlate : station.Stopper;
                    if (support && area == StartArea.Station2)
                        throw new InvalidOperationException(UiText.Get("Select the S2 backup target height."));
                    if (position == StationCylinderState.Between)
                        throw new InvalidOperationException(UiText.Get("Confirm the selected support or stopper Up/Down sensors before operating it."));
                    var up = position == StationCylinderState.Down;
                    if (support)
                        await station.SetBackupPlateUpAsync(up, activeToken);
                    else
                        await station.SetStopperUpAsync(up, activeToken);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
            activeToken.ThrowIfCancellationRequested();
            _log?.LogInformation("START preparation: {Area}, {Action} completed.", area, action);
            return true;
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested || _operations.IsShuttingDown)
        {
            _log?.LogInformation("START preparation: {Area}, {Action} cancelled.", area, action);
            return false;
        }
        catch (Exception exception) when (IsDeviceFailure(exception))
        {
            ReportManualFailure(area switch
            {
                StartArea.Supply => MachineAlarm.PcbSupply,
                StartArea.Placement or StartArea.Station1 => MachineAlarm.PcbPlacement,
                StartArea.PickupHead or StartArea.ShootingHead or StartArea.Station2 => MachineAlarm.BoltFastening,
                StartArea.Station3 => MachineAlarm.NgCarrierTransfer,
                _ => MachineAlarm.IoCommunication,
            }, exception);
            throw;
        }
    }

    private async Task RaiseStartToolingAsync(StartArea area, CancellationToken cancellationToken)
    {
        switch (area)
        {
            case StartArea.Placement or StartArea.Station1:
                var vacuumDetected = _io.GetInput(InputIo.PcbPlacementVacuumDetected);
                await _pcbPlacement.SetLiftDownAsync(false, cancellationToken);
                if (vacuumDetected || _io.GetInput(InputIo.PcbPlacementVacuumDetected))
                    throw new InvalidOperationException(UiText.Get("Release Placement vacuum before raising the IPM support."));
                await _pcbPlacement.SetIpmDownAsync(false, cancellationToken);
                break;
            case StartArea.PickupHead:
                await _fasteningStation.SetHeadDownAsync(FasteningHead.Pickup, false, cancellationToken);
                await _io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, cancellationToken);
                break;
            case StartArea.ShootingHead:
                await _fasteningStation.SetHeadDownAsync(FasteningHead.Shooting, false, cancellationToken);
                break;
            case StartArea.Station2:
                await _fasteningStation.SetHeadDownAsync(FasteningHead.Pickup, false, cancellationToken);
                await _fasteningStation.SetHeadDownAsync(FasteningHead.Shooting, false, cancellationToken);
                await _io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, cancellationToken);
                break;
            case StartArea.Station3:
                await _inspectionStation.SetLiftUpAsync(true, cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(area));
        }
    }

    // Teaching may coordinate a handler as well as its cylinder output.
    internal static bool IsTeachingOutputSupported(OutputIo output)
    {
        return output is OutputIo.PcbSupplyGripperClosed or OutputIo.PcbSupplyIpmFixerForward
            or OutputIo.PcbSupplyRotate or OutputIo.PcbPlacementHandlerDown
            or OutputIo.PcbPlacementIpmDown or OutputIo.PcbPlacementIpmSupport or OutputIo.PcbPlacementVacuumEjector
            or OutputIo.PcbPlacementStopperUp or OutputIo.PcbPlacementBackupPlateUp
            or OutputIo.PickupHeadDown or OutputIo.PickupTableDown or OutputIo.ShootingHeadDown
            or OutputIo.PickupHeadVacuumPump or OutputIo.ShootingHeadVacuumPump or OutputIo.ShootBolt
            or OutputIo.BoltFasteningStopperUp
            or OutputIo.NgCarrierPickupDown or OutputIo.NgCarrierGripperClose or OutputIo.NgShuttleDown
            or OutputIo.InspectionStopperUp or OutputIo.InspectionBackupPlateUp or OutputIo.InspectionProbeDown;
    }

    internal bool IsSetTeachingOutputAllowed(IoOutputStatus output)
    {
        if (!IsTeachingOutputSupported(output.Signal) || !_state.SetupEnabled)
            return false;
        if (IsInspectionXyStopRequired(output.Signal))
            return output.IsOn == true || output.IsOn == false
                && _state.GetMotionStatus(MotionGroup.InspectionGantry).Axes.Values.All(axis => MotionServiceBase.IsReadyAndStopped(axis.State));
        return output.Signal != OutputIo.PcbSupplyRotate
            || IsSetupMotionReady(MotionGroup.PcbSupply, live: false) && _pcbSupply.IsTeachingRotationAllowed;
    }

    internal async Task SetTeachingOutputAsync(
        IoOutputStatus output,
        CancellationToken cancellationToken,
        CancellationToken viewCancellation = default)
    {
        var activeToken = cancellationToken;
        try
        {
            if (!IsTeachingOutputSupported(output.Signal))
                return;
            using var operation = BeginManualOperation(
                () => _state.Available && _state.DoorInterlockReady && _state.SafetyReady
                    && (output.Signal != OutputIo.PcbSupplyRotate
                        || IsSetupMotionReady(MotionGroup.PcbSupply) && _pcbSupply.IsTeachingRotationAllowed),
                cancellationToken,
                viewCancellation);
            if (operation is null)
                return;
            activeToken = operation.Token;
            if (_state.IsRunningFor(includeOperations: false))
                return;
            operation.Token.ThrowIfCancellationRequested();
            var value = !_io.GetOutput(output.Signal);
            operation.Token.ThrowIfCancellationRequested();
            switch (output.Signal)
            {
                case OutputIo.ShootBolt or OutputIo.PcbSupplyIpmFixerForward:
                    _io.SetOutput(output.Signal, value);
                    break;
                case OutputIo.PcbSupplyRotate:
                    await _pcbSupply.SetTeachingRotationAsync(value, operation.Token);
                    break;
                case OutputIo.PcbPlacementHandlerDown:
                    await _pcbPlacement.SetLiftDownAsync(value, operation.Token);
                    break;
                case OutputIo.PcbPlacementIpmDown:
                    await _pcbPlacement.SetIpmDownAsync(value, operation.Token);
                    break;
                case OutputIo.PcbPlacementIpmSupport:
                    await _pcbPlacement.SetIpmSupportAsync(value, operation.Token);
                    break;
                case OutputIo.PcbPlacementVacuumEjector:
                    await _pcbPlacement.SetVacuumAsync(value, operation.Token);
                    break;
                case OutputIo.PickupHeadDown:
                    await _fasteningStation.SetHeadDownAsync(FasteningHead.Pickup, value, operation.Token);
                    break;
                case OutputIo.ShootingHeadDown:
                    await _fasteningStation.SetHeadDownAsync(FasteningHead.Shooting, value, operation.Token);
                    break;
                case OutputIo.PickupHeadVacuumPump:
                    await _fasteningStation.SetVacuumAsync(FasteningHead.Pickup, value, operation.Token);
                    break;
                case OutputIo.ShootingHeadVacuumPump:
                    await _fasteningStation.SetVacuumAsync(FasteningHead.Shooting, value, operation.Token);
                    break;
                case OutputIo.NgCarrierPickupDown:
                    await _inspectionStation.SetLiftUpAsync(!value, operation.Token);
                    break;
                case OutputIo.NgCarrierGripperClose:
                    await _inspectionStation.SetGripperOpenAsync(!value, operation.Token);
                    break;
                case OutputIo.NgShuttleDown:
                    await _ngConveyor.SetShuttleDownAsync(value, operation.Token);
                    break;
                case OutputIo.InspectionProbeDown or OutputIo.InspectionBackupPlateUp:
                    if (value && !MotionServiceBase.IsReadyAndStopped(_motions[MotionGroup.InspectionGantry]))
                        throw new MotionInterlockException(UiText.Get("Stop inspection XY before operating the NG pickup, LVDT or S3 backup"));
                    await _io.SetOutputAndWaitAsync(output.Signal, value, operation.Token);
                    break;
                case OutputIo.PcbSupplyGripperClosed
                    or OutputIo.PickupTableDown or OutputIo.PcbPlacementBackupPlateUp
                    or OutputIo.PcbPlacementStopperUp or OutputIo.BoltFasteningStopperUp
                    or OutputIo.InspectionStopperUp:
                    await _io.SetOutputAndWaitAsync(output.Signal, value, operation.Token);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(output));
            }
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested
            || viewCancellation.IsCancellationRequested
            || _operations.IsShuttingDown)
        {
        }
        catch (Exception exception) when (MachineController.IsDeviceFailure(exception))
        {
            ReportManualFailure(output.Area switch
            {
                HardwareArea.MainConveyor or HardwareArea.PcbPlacementStation
                    or HardwareArea.BoltFasteningStation or HardwareArea.InspectionStation => MachineAlarm.MainConveyor,
                HardwareArea.PcbSupply => MachineAlarm.PcbSupply,
                HardwareArea.PcbPlacementHandler => MachineAlarm.PcbPlacement,
                HardwareArea.BoltFastening => MachineAlarm.BoltFastening,
                HardwareArea.InspectionGantry => MachineAlarm.Inspection,
                HardwareArea.NgCarrierTransfer => MachineAlarm.NgCarrierTransfer,
                HardwareArea.NgShuttle => MachineAlarm.NgShuttle,
                _ => throw new ArgumentOutOfRangeException(nameof(output)),
            }, exception);
        }
    }
}
