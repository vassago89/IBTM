using System;
using System.Threading;
using System.Threading.Tasks;
using IBTM.Core;
using IBTM.Device;

namespace IBTM.NgConveyor;

public sealed class NgCarrierConveyor : AutoUnit
{
    private const int MotorStartDelayMilliseconds = 100;
    private readonly NgConveyorSettings _settings;
    private INgCarrierTransferFeedback? _transfer;
    private readonly UnitSettings _units;
    private CancellationTokenSource? _runCancellation;
    private volatile Movement _movement;
    private volatile EjectionPhase _ejectionPhase;
    private int _ejectRequested;
    private int _ejectCompleteRequested;

    public NgCarrierConveyor(
        IIoService io,
        NgConveyorSettings settings,
        UnitSettings units)
        : base(io, [
            InputIo.NgConveyorPosition1Occupied,
            InputIo.NgConveyorPosition2Occupied,
            InputIo.NgConveyorStopperUp,
            InputIo.NgConveyorStopperDown,
            InputIo.NgCarrierEjectButton,
            InputIo.NgCarrierEjectCompleteButton,
            InputIo.NgShuttleUp,
            InputIo.NgShuttleDown,
            InputIo.NgShuttleCarrierDetected,
        ], [OutputIo.NgConveyorRun])
    {
        _settings = settings;
        _units = units;
    }

    public void AttachTransfer(INgCarrierTransferFeedback transfer)
    {
        if (_transfer is not null)
            throw new InvalidOperationException(UiText.Get("NG transfer feedback is already attached."));
        _transfer = transfer;
        // Wake this loop without echoing Changed back to the inspection station.
        transfer.Changed += WakeRun;
    }

    public StationCylinderState ShuttleLift
    {
        get
        {
            switch ((Io.GetInput(InputIo.NgShuttleUp), Io.GetInput(InputIo.NgShuttleDown)))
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

    public int CarrierCount
    {
        get
        {
            return (Io.GetInput(InputIo.NgConveyorPosition1Occupied) ? 1 : 0)
                + (Io.GetInput(InputIo.NgConveyorPosition2Occupied) ? 1 : 0)
                + (Io.GetInput(InputIo.NgShuttleCarrierDetected) ? 1 : 0);
        }
    }

    public bool AlarmRequired => CarrierCount >= _settings.AlarmCarrierCount;

    public bool Full => CarrierCount == 3;

    // Operator removal is unfinished until COMPLETE, even between EJECT presses or after STOP.
    public bool IsEjectionPending => _ejectionPhase != EjectionPhase.Idle;

    // Pending ownership is cleared by the release operation, never by presence DI.
    private bool IsTransferClear
    {
        get
        {
            return _transfer?.IsClear == true
                && Io.GetInput(InputIo.NgCarrierGripperOpen)
                && !Io.GetInput(InputIo.NgCarrierGripperClosed);
        }
    }

    public bool IsReceiveAllowed
    {
        get
        {
            return _units.NgConveyor
                && ShuttleLift == StationCylinderState.Up
                && !Io.GetInput(InputIo.NgShuttleCarrierDetected)
                && IsAcceptCarrierAllowed();
        }
    }

    private bool NeedsCompaction
    {
        get
        {
            return !Io.GetInput(InputIo.NgConveyorPosition1Occupied)
                && Io.GetInput(InputIo.NgConveyorPosition2Occupied);
        }
    }

    private bool IsAcceptCarrierAllowed(bool? runCommandOn = null)
    {
        return _movement == Movement.None
            && _ejectionPhase == EjectionPhase.Idle
            && Volatile.Read(ref _ejectRequested) == 0
            && !NeedsCompaction
            && !Io.GetInput(InputIo.NgCarrierEjectButton)
            && !(runCommandOn ?? Io.GetOutput(OutputIo.NgConveyorRun));
    }

    protected override void OnInputChanged(InputIo input, bool value)
    {
        // InputChanged supplies button edges; held buttons and presses during movement
        // must not become another ejection when the current operation ends.
        if (value && IsRunning && _units.NgConveyor)
        {
            switch (input)
            {
                case InputIo.NgCarrierEjectButton
                    when Step is NgConveyorState.ReadyToEject or NgConveyorState.Full or NgConveyorState.WaitingForEjectConfirmation:
                    if (_ejectionPhase == EjectionPhase.Ejecting
                        || Volatile.Read(ref _ejectCompleteRequested) != 0
                        || Io.GetInput(InputIo.NgCarrierEjectCompleteButton))
                        break;
                    if (_movement != Movement.None || Io.GetOutput(OutputIo.NgConveyorRun))
                        break;
                    if (CarrierCount > 0)
                        Interlocked.Exchange(ref _ejectRequested, 1);
                    break;
                case InputIo.NgCarrierEjectCompleteButton when _ejectionPhase == EjectionPhase.WaitingForConfirmation:
                    if (Volatile.Read(ref _ejectRequested) == 0 && !Io.GetInput(InputIo.NgCarrierEjectButton))
                        Interlocked.Exchange(ref _ejectCompleteRequested, 1);
                    break;
            }
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var run = BeginConveyorOperation(cancellationToken);
        cancellationToken = run.Token;
        var motor = new ConveyorRun(
            Io, OutputIo.NgConveyorRun, OutputIo.NgConveyorNormalSpeed, cancellationToken,
            OutputIo.NgCarrierEjectLamp, OutputIo.NgCarrierEjectCompleteLamp);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            BeginRun();
            StopMotor();
            _movement = Movement.None;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (Volatile.Read(ref _ejectRequested) != 0)
                {
                    _ejectionPhase = EjectionPhase.Ejecting;
                    Interlocked.Exchange(ref _ejectRequested, 0);
                    NotifyChanged();
                }
                var state = GetNextStep(Io.GetOutput(OutputIo.NgConveyorRun));
                cancellationToken.ThrowIfCancellationRequested();
                var buttonsEnabled = _units.NgConveyor;
                var ejectLamp = buttonsEnabled
                    && state is NgConveyorState.ReadyToEject or NgConveyorState.Full or NgConveyorState.WaitingForEjectConfirmation
                    && Volatile.Read(ref _ejectCompleteRequested) == 0
                    && !Io.GetOutput(OutputIo.NgConveyorRun)
                    && CarrierCount > 0;
                if (Io.GetOutput(OutputIo.NgCarrierEjectLamp) != ejectLamp)
                    Io.SetOutput(OutputIo.NgCarrierEjectLamp, ejectLamp);
                var completeLamp = buttonsEnabled && state == NgConveyorState.WaitingForEjectConfirmation;
                if (Io.GetOutput(OutputIo.NgCarrierEjectCompleteLamp) != completeLamp)
                    Io.SetOutput(OutputIo.NgCarrierEjectCompleteLamp, completeLamp);
                switch (state)
                {
                    case NgConveyorState.LoweringShuttle:
                        EnterStep(state);
                        if (Volatile.Read(ref _ejectRequested) != 0)
                            continue;
                        if (!IsTransferClear)
                        {
                            await WaitForChangeAsync(cancellationToken);
                            continue;
                        }
                        await Io.SetOutputAndWaitAsync(OutputIo.NgShuttleDown, true, cancellationToken);
                        break;
                    case NgConveyorState.RaisingShuttle:
                        EnterStep(state);
                        await SetShuttleDownAsync(false, cancellationToken);
                        break;
                    case NgConveyorState.MovingToPosition1 or NgConveyorState.MovingToPosition2:
                        EnterStep(state);
                        var toPosition1 = state == NgConveyorState.MovingToPosition1;
                        _movement = toPosition1 ? Movement.ToPosition1 : Movement.ToPosition2;
                        await Io.SetOutputAndWaitAsync(OutputIo.NgConveyorStopperUp, true, cancellationToken);
                        await RunUntilAsync(
                            toPosition1 ? InputIo.NgConveyorPosition1Occupied : InputIo.NgConveyorPosition2Occupied,
                            cancellationToken);
                        NotifyChanged();
                        break;
                    case NgConveyorState.WaitingForShuttleUp:
                        EnterStep(state, waitingFor:
                            "destination reached; wait for shuttle carrier detection OFF and shuttle UP");
                        if (ShuttleLift != StationCylinderState.Up)
                        {
                            await WaitForChangeAsync(cancellationToken);
                            continue;
                        }

                        _movement = Movement.None;
                        NotifyChanged();
                        break;
                    case NgConveyorState.EjectingCarrier:
                        EnterStep(state, waitingFor:
                            $"P1 then {_settings.EjectRunSeconds:F3} s; P1={Io.GetInput(InputIo.NgConveyorPosition1Occupied)}, P2={Io.GetInput(InputIo.NgConveyorPosition2Occupied)}, P3={Io.GetInput(InputIo.NgShuttleCarrierDetected)}");
                        if (CarrierCount > 0)
                        {
                            var duration = TimeSpan.FromSeconds(_settings.EjectRunSeconds);
                            await Io.SetOutputAndWaitAsync(OutputIo.NgConveyorStopperUp, false, cancellationToken);
                            await RunToSensorAsync(InputIo.NgConveyorPosition1Occupied, cancellationToken);
                            await Task.Delay(duration, cancellationToken);
                            StopMotor();
                        }
                        // Keep the stopper down until the operator confirms carrier removal.
                        _ejectionPhase = EjectionPhase.WaitingForConfirmation;
                        NotifyChanged();
                        break;
                    case NgConveyorState.CompactingCarriers:
                        EnterStep(state);
                        _movement = Movement.Compacting;
                        await Io.SetOutputAndWaitAsync(OutputIo.NgConveyorStopperUp, true, cancellationToken);
                        await RunUntilAsync(InputIo.NgConveyorPosition1Occupied, cancellationToken);
                        _movement = Movement.None;
                        NotifyChanged();
                        break;
                    case NgConveyorState.WaitingForEjectConfirmation:
                        EnterStep(state);
                        if (Volatile.Read(ref _ejectCompleteRequested) == 0)
                        {
                            await WaitForChangeAsync(cancellationToken);
                            continue;
                        }
                        while (Io.GetInput(InputIo.NgCarrierEjectButton) || Io.GetInput(InputIo.NgCarrierEjectCompleteButton))
                            await WaitForChangeAsync(cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!Io.GetInput(InputIo.NgConveyorStopperUp) || Io.GetInput(InputIo.NgConveyorStopperDown))
                            await Io.SetOutputAndWaitAsync(OutputIo.NgConveyorStopperUp, true, cancellationToken);
                        Interlocked.Exchange(ref _ejectCompleteRequested, 0);
                        _ejectionPhase = EjectionPhase.Idle;
                        NotifyChanged();
                        break;
                    case NgConveyorState.WaitingForTransferRelease:
                        EnterStep(state, waitingFor:
                            $"pickup Up={_transfer?.IsRaised}, pending={_transfer?.IsTransferPending}, "
                                + $"gripper Open={Io.GetInput(InputIo.NgCarrierGripperOpen)}, "
                                + $"Closed={Io.GetInput(InputIo.NgCarrierGripperClosed)}");
                        await WaitForChangeAsync(cancellationToken);
                        break;
                    case NgConveyorState.WaitingForShuttleDown:
                        EnterStep(state, waitingFor:
                            $"shuttle={ShuttleLift}, accept={IsAcceptCarrierAllowed()}, movement={_movement}, ejection={_ejectionPhase}");
                        await WaitForChangeAsync(cancellationToken);
                        break;
                    case NgConveyorState.WaitingForCarrier or NgConveyorState.Full
                        or NgConveyorState.ReadyToEject:
                        EnterStep(state);
                        await WaitForChangeAsync(cancellationToken);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(state), state, UiText.Get("Unsupported NG conveyor step."));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            motor.Failure = exception;
        }
        try
        {
            motor.Dispose();
        }
        finally
        {
            Interlocked.CompareExchange(ref _runCancellation, null, run);
            _movement = Movement.None;
            // An interrupted ejection still needs operator confirmation, not an
            // automatic refill on START. This records permission, not carrier position.
            if (_ejectionPhase == EjectionPhase.Ejecting)
                _ejectionPhase = EjectionPhase.WaitingForConfirmation;
            Interlocked.Exchange(ref _ejectRequested, 0);
            Interlocked.Exchange(ref _ejectCompleteRequested, 0);
            EndRun(cancellationToken);
        }
    }

    internal NgConveyorState GetNextStep(bool runCommandOn)
    {
        if (!_units.NgConveyor)
            return NgConveyorState.WaitingForCarrier;

        // A loaded shuttle stays DOWN, including full capacity and operator ejection.
        // Inspection can leave the handoff only after this lowering completes.
        if (Io.GetInput(InputIo.NgShuttleCarrierDetected)
            && (IsEjectionPending || IsAcceptCarrierAllowed(runCommandOn)))
        {
            if (!IsTransferClear)
                return NgConveyorState.WaitingForTransferRelease;
            if (ShuttleLift != StationCylinderState.Down)
                return NgConveyorState.LoweringShuttle;
        }
        switch (_ejectionPhase)
        {
            case EjectionPhase.Ejecting:
                return NgConveyorState.EjectingCarrier;
            case EjectionPhase.WaitingForConfirmation:
                return NgConveyorState.WaitingForEjectConfirmation;
        }

        if (ShuttleLift != StationCylinderState.Up && !runCommandOn && !Io.GetInput(InputIo.NgShuttleCarrierDetected))
        {
            var destinationReached = _movement switch
            {
                Movement.None => true,
                Movement.ToPosition1 => Io.GetInput(InputIo.NgConveyorPosition1Occupied),
                Movement.ToPosition2 => Io.GetInput(InputIo.NgConveyorPosition2Occupied),
                _ => false,
            };
            if (destinationReached)
                return IsTransferClear
                    ? NgConveyorState.RaisingShuttle : NgConveyorState.WaitingForTransferRelease;
        }
        switch (_movement)
        {
            case Movement.ToPosition1 or Movement.ToPosition2:
                // RunUntilAsync already finished this move. Missing feedback cannot restart it.
                return NgConveyorState.WaitingForShuttleUp;
            case Movement.Compacting:
                return NgConveyorState.CompactingCarriers;
        }

        if (NeedsCompaction)
            return NgConveyorState.CompactingCarriers;
        if (!Io.GetInput(InputIo.NgShuttleCarrierDetected))
            return Io.GetInput(InputIo.NgConveyorPosition1Occupied) ? NgConveyorState.ReadyToEject : NgConveyorState.WaitingForCarrier;
        if (Full)
            return NgConveyorState.Full;
        if (ShuttleLift != StationCylinderState.Down)
            return NgConveyorState.WaitingForShuttleDown;
        if (!Io.GetInput(InputIo.NgConveyorPosition1Occupied))
            return NgConveyorState.MovingToPosition1;
        return !Io.GetInput(InputIo.NgConveyorPosition2Occupied) ? NgConveyorState.MovingToPosition2 : NgConveyorState.Full;
    }

    public Task SetShuttleDownAsync(bool down, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (down && (_ejectionPhase != EjectionPhase.Idle || Volatile.Read(ref _ejectRequested) != 0))
            throw new MotionInterlockException(UiText.Get("Complete NG carrier ejection before lowering the shuttle."));
        if (!IsTransferClear)
            throw new MotionInterlockException(UiText.Get("Complete the NG transfer release and raise the open pickup before moving the shuttle."));
        return Io.SetOutputAndWaitAsync(OutputIo.NgShuttleDown, down, cancellationToken);
    }

    public async Task RunMotorAsync(CancellationToken cancellationToken)
    {
        using var run = BeginConveyorOperation(cancellationToken);
        cancellationToken = run.Token;
        using var motor = new ConveyorRun(
            Io, OutputIo.NgConveyorRun, OutputIo.NgConveyorNormalSpeed, cancellationToken,
            OutputIo.NgCarrierEjectLamp, OutputIo.NgCarrierEjectCompleteLamp);
        try
        {
            StopMotor();
            await PrepareMotorAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Io.SetOutput(OutputIo.NgConveyorRun, true);
            if (Io.GetOutput(OutputIo.NgConveyorRun))
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            motor.Failure = exception;
        }
        finally
        {
            Interlocked.CompareExchange(ref _runCancellation, null, run);
        }
    }

    private CancellationTokenSource BeginConveyorOperation(CancellationToken cancellationToken)
    {
        var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var previous = Interlocked.Exchange(ref _runCancellation, run);
        OperationCancellation.CancelIfNotDisposed(previous);
        return run;
    }

    public void Stop()
    {
        var run = Interlocked.Exchange(ref _runCancellation, null);
        using var motor = new ConveyorRun(
            Io, OutputIo.NgConveyorRun, OutputIo.NgConveyorNormalSpeed, CancellationToken.None,
            OutputIo.NgCarrierEjectLamp, OutputIo.NgCarrierEjectCompleteLamp);
        try
        {
            OperationCancellation.CancelIfNotDisposed(run);
        }
        catch (Exception exception)
        {
            motor.Failure = exception;
        }
    }

    internal async Task RunUntilAsync(
        InputIo destination,
        CancellationToken cancellationToken)
    {
        if (Io.GetInput(destination))
            return;

        using var motor = new ConveyorRun(Io, OutputIo.NgConveyorRun, OutputIo.NgConveyorNormalSpeed, cancellationToken);
        try
        {
            await RunToSensorAsync(destination, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(_settings.CarrierStopDelaySeconds), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // An arrival pulse must not lead to another move after the timed stop.
            if (!Io.GetInput(destination))
                throw new MotionInterlockException(UiText.Format(
                    $"{UiText.Get(destination)}: carrier not detected after the conveyor stop delay."));
        }
        catch (Exception exception)
        {
            motor.Failure = exception;
        }
    }

    private async Task RunToSensorAsync(InputIo destination, CancellationToken cancellationToken)
    {
        await PrepareMotorAsync(cancellationToken);
        // Arm the full arrival timeout immediately before RUN so a brief sensor pulse is retained.
        using var arrival = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var arrived = Io.WaitForInputAsync(destination, true, arrival.Token);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Io.SetOutput(OutputIo.NgConveyorRun, true);
            await arrived;
        }
        finally
        {
            // A failed start can leave the arrival wait subscribed.
            arrival.Cancel();
            await arrived.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void StopMotor()
    {
        Io.SetOutput(OutputIo.NgConveyorRun, false);
        Io.SetOutput(OutputIo.NgConveyorNormalSpeed, false);
    }

    private async Task PrepareMotorAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Io.SetOutput(OutputIo.NgConveyorNormalSpeed, true);
        cancellationToken.ThrowIfCancellationRequested();
        Io.SetOutput(OutputIo.NgConveyorReverse, false);
        await Task.Delay(MotorStartDelayMilliseconds, cancellationToken);
    }
}
