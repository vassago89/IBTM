using System;
using System.Threading;
using System.Threading.Tasks;
using IBTM.BackupPlate;
using IBTM.Conveyor;
using IBTM.Core;
using IBTM.Device;
using IBTM.Inspection;
using IBTM.NgConveyor;
using IBTM.Storage;
using Xunit;
using static IBTM.Virtual.Tests.VirtualTestSupport;

namespace IBTM.Virtual.Tests;

public sealed class NgHandoffTests
{
    [Fact]
    public async Task ClosedGripperWithoutPickupHistoryDoesNotReleaseOrRaiseAutomatically()
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var transfer = system.Inspection;
        await transfer.SetGripperOpenAsync(false);
        system.Io.SetInput(InputIo.NgCarrierDetected, true);
        Assert.False(transfer.IsTransferPending);
        Assert.True(transfer.IsRaised);
        Assert.Equal(InspectionStationState.PreparingTransfer, transfer.NextStep);
        var wroteOutput = false;
        system.Io.OutputChanged += (output, value) => wroteOutput = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => transfer.RunAsync());

        Assert.False(wroteOutput);
        Assert.Equal(NgTransferGripperState.Closed, transfer.Gripper);
        Assert.True(system.Io.GetOutput(OutputIo.NgCarrierGripperClose));
    }

    [Fact]
    public async Task EmptyStartAndRestartHoldInspectionXyUntilCarrierSeatingIsRequested()
    {
        var system = await CreateAsync(new UnitSettings { MainConveyor = true });
        using var motion = system.Motion;
        var inspection = system.Inspection;
        system.Io.SetInput(InputIo.InspectionHeatSink1Present, false);
        await inspection.Station.SetBackupPlateUpAsync(false, CancellationToken.None);
        var returns = 0;
        inspection.Trace += message =>
        {
            if (message.StartsWith("InspectionStation: ReturningToWaitingPosition ", StringComparison.Ordinal))
                Interlocked.Increment(ref returns);
        };
        using var stop = new CancellationTokenSource();
        using var restartStop = new CancellationTokenSource();
        var run = inspection.RunAsync(stop.Token);
        try
        {
            Assert.True(await WaitUntilAsync(() => inspection.Step is InspectionStationState.Waiting,
                TimeSpan.FromSeconds(1)));
            Assert.Equal(0, Volatile.Read(ref returns));
            foreach (var present in new[] { true, false, true, false })
            {
                system.Io.SetInput(InputIo.InspectionHeatSink1Present, present);
                var expected = present ? InspectionStationState.WaitingForConveyor : InspectionStationState.Waiting;
                Assert.True(await WaitUntilAsync(() => Equals(inspection.Step, expected), TimeSpan.FromSeconds(1)));
            }
            Assert.Equal(0, Volatile.Read(ref returns));
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));

            await motion.AdjustAxisAsync(MotionAxis.X, 2, 1_000);
            run = inspection.RunAsync(restartStop.Token);
            Assert.True(await WaitUntilAsync(() => inspection.Step is InspectionStationState.Waiting,
                TimeSpan.FromSeconds(1)));
            Assert.False(inspection.IsRearDischargeReady);
            system.Io.SetOutput(OutputIo.MainConveyorRun, true);
            system.Io.SetInput(InputIo.InspectionHeatSink2Present, true);
            Assert.True(await WaitUntilAsync(() => inspection.Step is InspectionStationState.WaitingForConveyor,
                TimeSpan.FromSeconds(1)));
            Assert.Equal(0, Volatile.Read(ref returns));
            Assert.Equal(2, motion.Position.X);

            system.Io.SetOutput(OutputIo.MainConveyorRun, false);
            inspection.RequestCarrierSeating(inspection.Station.CurrentJob);
            Assert.True(await WaitUntilAsync(() => inspection.Step is InspectionStationState.WaitingForBackupDown,
                TimeSpan.FromSeconds(1)));
            Assert.Equal(0, motion.Position.X);
            Assert.True(inspection.Station.CarrierSeated);
        }
        finally
        {
            stop.Cancel();
            restartStop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeatingAlwaysCommandsXyAndUsesMotionCompletion(bool ng)
    {
        var system = await CreateAsync(new UnitSettings { MainConveyor = true });
        using var motion = system.Motion;
        var inspection = system.Inspection;
        await inspection.Station.PrepareToReceiveAsync(default);
        if (ng)
            inspection.Station.Complete();
        motion.SetAxisPosition(MotionAxis.X, 0.04, homed: true);
        var moves = 0;
        motion.MovingChanged += moving =>
        {
            Assert.True(inspection.IsBackupLowered);
            if (moving)
                moves++;
            else
                motion.SetAxisPosition(MotionAxis.X, 0.08, homed: true);
        };

        await inspection.SeatStationAsync(default);

        Assert.Equal(1, moves);
        Assert.True(inspection.Station.CarrierSeated);
        Assert.Equal(ng ? InspectionStationState.PickingCarrier : InspectionStationState.WaitingForBackupDown,
            inspection.NextStep);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RearDischargeWaitsForCompletedReturnMove(bool cancelReturn)
    {
        var system = await CreateAsync(new UnitSettings { MainConveyor = true });
        using var motion = system.Motion;
        var transfer = system.Inspection;
        var assembly = transfer.Station.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.PcbBarcode = "PCB-OK";
        assembly.CompleteInspection();
        transfer.Station.Complete(transfer.Station.CurrentJob);
        await transfer.Station.SetBackupPlateUpAsync(false, CancellationToken.None);
        await motion.AdjustAxisAsync(MotionAxis.X, 0.04, 1_000);
        Assert.False(transfer.IsRearDischargeReady);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var moves = 0;
        motion.MovingChanged += moving =>
        {
            if (moving)
            {
                Assert.Equal(InspectionStationState.ReturningToWaitingPosition, transfer.Step);
                Assert.False(transfer.IsRearDischargeReady);
                Interlocked.Increment(ref moves);
                if (cancelReturn)
                    stop.Cancel();
            }
        };
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transfer.Changed += () =>
        {
            if (transfer.IsRearDischargeReady)
                waiting.TrySetResult();
        };
        var run = transfer.RunAsync(stop.Token);
        try
        {
            if (cancelReturn)
            {
                await run.WaitAsync(TimeSpan.FromSeconds(1));
                Assert.False(waiting.Task.IsCompleted);
            }
            else
            {
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(1));
                Assert.Equal(0, motion.Position.X);
                Assert.False(motion.IsMoving);
                system.Io.SetOutput(OutputIo.MainConveyorRun, true);
                await Task.Delay(50);
            }
            Assert.Equal(1, Volatile.Read(ref moves));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
        Assert.False(transfer.IsRearDischargeReady);
    }

    [Fact]
    public async Task PickupStaysAtTargetWhileBackupIsRaised()
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var transfer = system.Inspection;
        await transfer.Station.PrepareToReceiveAsync(CancellationToken.None);
        await motion.AdjustAxisAsync(MotionAxis.X, 0.04, 1_000);

        await transfer.MoveToCarrierAsync(NgTransferDestination.Station, CancellationToken.None);
        Assert.Equal(0, motion.Position.X);

        await transfer.SetLiftUpAsync(false);
        await Assert.ThrowsAsync<MotionInterlockException>(() =>
            transfer.MoveToCarrierAsync(NgTransferDestination.Station, CancellationToken.None));

        await transfer.SetLiftUpAsync(true);
        await transfer.Station.SeatAsync(CancellationToken.None);
        await Assert.ThrowsAsync<MotionInterlockException>(() =>
            transfer.MoveToCarrierAsync(NgTransferDestination.Station, CancellationToken.None));
        motion.MovingChanged += moving => Assert.False(moving);
        await transfer.ExecuteTransferAsync(InspectionStationState.PickingCarrier, CancellationToken.None);
        Assert.True(transfer.IsTransferPending);
        Assert.True(transfer.IsRaised);
        Assert.Equal(NgTransferGripperState.Closed, transfer.Gripper);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PickupLowersStationPlateOnlyAfterGripAndRiseAndWaitsForPlateDown(bool cancelBeforeRise)
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var io = system.Io;
        var transfer = system.Inspection;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var rising = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loweringPlate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.NgCarrierPickupDown && !on && transfer.IsTransferPending)
            {
                Assert.Equal(NgTransferGripperState.Closed, transfer.Gripper);
                Assert.True(io.GetOutput(OutputIo.InspectionBackupPlateUp));
                io.AutoResponseEnabled = false;
                rising.TrySetResult();
            }
            if (output == OutputIo.InspectionBackupPlateUp && !on)
            {
                Assert.True(transfer.IsRaised);
                Assert.Equal(NgTransferGripperState.Closed, transfer.Gripper);
                Assert.Equal((0d, 0d), (motion.Position.X, motion.Position.Y));
                loweringPlate.TrySetResult();
            }
        };
        var pickup = transfer.ExecuteTransferAsync(InspectionStationState.PickingCarrier, stop.Token);
        try
        {
            await rising.Task.WaitAsync(stop.Token);
            Assert.False(pickup.IsCompleted);
            Assert.Equal(StationCylinderState.Up, transfer.Station.BackupPlate);
            if (cancelBeforeRise)
            {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pickup);
                Assert.False(loweringPlate.Task.IsCompleted);
                Assert.True(io.GetOutput(OutputIo.InspectionBackupPlateUp));
                return;
            }

            io.SetInputs((InputIo.NgCarrierPickupDown, false), (InputIo.NgCarrierPickupUp, true));
            await loweringPlate.Task.WaitAsync(stop.Token);
            Assert.False(pickup.IsCompleted); // A DOWN command alone cannot admit shuttle travel.
            Assert.True(transfer.IsTransferPending);
            io.SetInputs((InputIo.InspectionBackupPlateUp, false), (InputIo.InspectionBackupPlateDown, true));
            Assert.True(await pickup);
            Assert.Equal(StationCylinderState.Down, transfer.Station.BackupPlate);
            Assert.Equal(StationCylinderState.Down, transfer.Station.Stopper);
            Assert.True(transfer.IsTransferPending);
        }
        finally
        {
            stop.Cancel();
            await ((Task)pickup).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing
                | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task CancelledLiftDoesNotReportLostGripOrChangeTransferOwnership()
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var transfer = system.Inspection;
        await transfer.ExecuteTransferAsync(InspectionStationState.PickingCarrier, CancellationToken.None);
        system.Io.SetInputs(
            (InputIo.NgCarrierGripperClosed, false), (InputIo.NgCarrierGripperOpen, false));
        var commanded = false;
        system.Io.OutputChanged += (output, value) => commanded = true;
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.SetLiftUpAsync(true, stop.Token));

        Assert.False(commanded);
        Assert.True(transfer.IsTransferPending);
        await Assert.ThrowsAsync<MotionInterlockException>(() => transfer.SetLiftUpAsync(true));
    }

    [Fact]
    public async Task DisabledNgConveyorBlocksProductionHandoff()
    {
        var units = new UnitSettings { MainConveyor = false, NgConveyor = false };
        var system = await CreateAsync(units);
        using var motion = system.Motion;
        var transfer = system.Inspection;
        transfer.Station.GetAssembly(HeatSinkSlot.HeatSink1)
            .PcbBarcode = null;
        transfer.Station.Complete(transfer.Station.CurrentJob);

        Assert.False(system.Conveyor.IsReceiveAllowed);
        Assert.Equal(InspectionStationState.WaitingForDestination, transfer.NextStep);
        Assert.False(transfer.IsTransferPending);

        units.NgConveyor = true;
        Assert.True(system.Conveyor.IsReceiveAllowed);
        Assert.Equal(InspectionStationState.PickingCarrier, transfer.NextStep);
    }

    [Fact]
    public async Task DisabledInspectionKeepsPendingTransferAndPickupClearanceInterlocks()
    {
        var units = new UnitSettings { MainConveyor = false };
        var system = await CreateAsync(units);
        using var motion = system.Motion;
        var transfer = system.Inspection;
        await transfer.ExecuteTransferAsync(InspectionStationState.PickingCarrier, CancellationToken.None);
        SetCarrier(system.Io, InputIo.InspectionHeatSink1Present, false);
        units.Inspection = false;

        Assert.True(transfer.IsTransferPending);
        Assert.False(transfer.IsReceiveAllowed);
        Assert.False(transfer.IsRearDischargeReady);

        await transfer.SetGripperOpenAsync(true);
        await transfer.SetLiftUpAsync(false);
        Assert.False(transfer.IsRearDischargeReady);
        await transfer.SetLiftUpAsync(true);
        Assert.True(transfer.IsReceiveAllowed);
        Assert.True(transfer.IsRearDischargeReady);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyLoweredShuttleRisesBeforeInspectionPickup(bool pickupNeedsPreparation)
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var io = system.Io;
        await system.Conveyor.SetShuttleDownAsync(true);
        Assert.False(system.Io.GetInput(InputIo.NgShuttleCarrierDetected));
        if (pickupNeedsPreparation)
        {
            await system.Inspection.SetLiftUpAsync(false);
        }
        var picked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.NgCarrierGripperClose && on)
            {
                Assert.Equal(StationCylinderState.Up, system.Conveyor.ShuttleLift);
                picked.TrySetResult();
            }
            if (output == OutputIo.NgShuttleDown && !on)
            {
                Assert.False(system.Inspection.IsTransferPending);
                Assert.True(system.Inspection.IsRaised);
                Assert.Equal(NgTransferGripperState.Open, system.Inspection.Gripper);
            }
        };
        using var stop = new CancellationTokenSource();
        var inspection = system.Inspection.RunAsync(stop.Token);
        system.Inspection.Station.Complete(system.Inspection.Station.CurrentJob);
        var conveyor = system.Conveyor.RunAsync(stop.Token);
        try
        {
            await picked.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(system.Inspection.IsTransferPending);
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(inspection, conveyor).WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransferIgnoresPickupDetectionWhileDisplayStillUpdates(bool detected)
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var io = system.Io;
        var transfer = system.Inspection;
        var signals = new IoSignals([new NgCarrierTransferHardwareSettings()], io);
        var workChanges = 0;
        system.Inspection.Changed += () => workChanges++;
        foreach (var value in new[] { !detected, detected })
        {
            io.SetInput(InputIo.NgCarrierDetected, value);
            Assert.Equal(value, signals.Inputs[InputIo.NgCarrierDetected].IsOn);
            Assert.False(transfer.IsTransferPending);
        }
        Assert.Equal(0, workChanges);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await transfer.ExecuteTransferAsync(InspectionStationState.PickingCarrier, stop.Token);
        Assert.True(transfer.IsTransferPending);
        Assert.True(transfer.IsRaised);
        Assert.Equal(NgTransferGripperState.Closed, transfer.Gripper);
        SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
        Assert.Equal(InspectionStationState.PlacingCarrier,
            transfer.NextStep);

        var changedDuringTravel = false;
        motion.PositionChanged += (x, y, z) =>
        {
            changedDuringTravel = true;
            io.SetInput(InputIo.NgCarrierDetected, !io.GetInput(InputIo.NgCarrierDetected));
        };
        foreach (var value in new[] { false, true })
        {
            io.SetInput(InputIo.NgCarrierDetected, value);
            Assert.True(transfer.IsTransferPending);
            Assert.Equal(NgTransferGripperState.Closed, transfer.Gripper);
        }
        io.SetInput(InputIo.NgShuttleCarrierDetected, true);
        await transfer.ExecuteTransferAsync(InspectionStationState.PlacingCarrier, stop.Token);
        Assert.True(changedDuringTravel);
        Assert.False(transfer.IsTransferPending);
        Assert.True(transfer.IsClear);
        Assert.Equal(InspectionStationState.WaitingForShuttleDown, transfer.NextStep);
        Assert.Equal(io.GetInput(InputIo.NgCarrierDetected), signals.Inputs[InputIo.NgCarrierDetected].IsOn);
    }

    [Fact]
    public async Task ReleasedCarrierMustRemainDetectedBeforePickupRises()
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var transfer = system.Inspection;
        var io = system.Io;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await transfer.ExecuteTransferAsync(InspectionStationState.PickingCarrier, stop.Token);
        SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
        io.SetInput(InputIo.NgShuttleCarrierDetected, true);
        var releaseRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.OutputChanged += (output, on) =>
        {
            if (output != OutputIo.NgCarrierGripperClose || on)
                return;
            io.SetInput(InputIo.NgShuttleCarrierDetected, false);
            releaseRequested.TrySetResult();
        };
        var scheduler = new ConcurrentExclusiveSchedulerPair();
        try
        {
            await Task.Factory.StartNew(async () =>
            {
                var placing = transfer.ExecuteTransferAsync(InspectionStationState.PlacingCarrier, stop.Token);
                try
                {
                    await releaseRequested.Task.WaitAsync(stop.Token);
                    io.SetInput(InputIo.NgShuttleCarrierDetected, true);
                    io.SetInput(InputIo.NgShuttleCarrierDetected, false);
                    await Task.Yield();
                    Assert.True(io.GetOutput(OutputIo.NgCarrierPickupDown));
                    Assert.False(placing.IsCompleted);

                    io.SetInput(InputIo.NgShuttleCarrierDetected, true);
                    await placing;
                    Assert.True(transfer.IsRaised);
                }
                finally
                {
                    stop.Cancel();
                    await ((Task)placing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing
                        | ConfigureAwaitOptions.ContinueOnCapturedContext);
                }
            }, CancellationToken.None, TaskCreationOptions.None, scheduler.ExclusiveScheduler).Unwrap();
        }
        finally
        {
            scheduler.Complete();
            await scheduler.Completion;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task InspectionReturnsOnlyAfterShuttleDown(bool restartWhileWaiting, bool full)
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var io = system.Io;
        var transfer = system.Inspection;
        io.SetInputs((InputIo.NgConveyorPosition1Occupied, full), (InputIo.NgConveyorPosition2Occupied, full));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await transfer.ExecuteTransferAsync(InspectionStationState.PickingCarrier, stop.Token);
        SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
        io.SetInput(InputIo.NgShuttleCarrierDetected, true);
        await transfer.ExecuteTransferAsync(InspectionStationState.PlacingCarrier, stop.Token);
        Assert.True(transfer.IsClear);
        Assert.Equal(NgTransferGripperState.Open, transfer.Gripper);
        Assert.Equal(InspectionStationState.WaitingForShuttleDown, transfer.NextStep);
        Assert.Equal(NgConveyorState.LoweringShuttle, system.Conveyor.GetNextStep(system.Io.GetOutput(OutputIo.NgConveyorRun)));

        // Delay the real feedback after the shuttle receives its DOWN command.
        io.AutoResponseEnabled = false;
        var movedBeforeDown = false;
        motion.PositionChanged += (x, y, z) =>
            movedBeforeDown |= system.Conveyor.ShuttleLift != StationCylinderState.Down;
        using var firstRun = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var inspection = transfer.RunAsync(firstRun.Token);
        if (restartWhileWaiting)
        {
            firstRun.Cancel();
            await inspection.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(InspectionStationState.WaitingForShuttleDown, transfer.NextStep);
            inspection = transfer.RunAsync(stop.Token);
        }
        var conveyor = system.Conveyor.RunAsync(stop.Token);
        try
        {
            Assert.True(await WaitUntilAsync(
                () => io.GetOutput(OutputIo.NgShuttleDown), TimeSpan.FromSeconds(1)));
            Assert.Equal((10d, 10d, 0d), motion.Position);
            Assert.Equal(InspectionStationState.WaitingForShuttleDown, transfer.NextStep);
            io.SetInput(InputIo.NgShuttleUp, false);
            Assert.Equal(InspectionStationState.WaitingForShuttleDown, transfer.NextStep);
            await Assert.ThrowsAsync<MotionInterlockException>(
                () => transfer.MoveToAsync(new(), cancellationToken: stop.Token));
            io.SetInputs((InputIo.NgShuttleUp, true), (InputIo.NgShuttleDown, true));
            Assert.Equal(InspectionStationState.WaitingForShuttleDown, transfer.NextStep);
            io.SetInput(InputIo.NgShuttleUp, false);
            Assert.True(await WaitUntilAsync(
                () => VirtualTestSupport.IsAt(transfer.Motion.Feedback, new()) && transfer.NextStep == InspectionStationState.Waiting,
                TimeSpan.FromSeconds(1)));
            Assert.False(movedBeforeDown);
            if (full)
            {
                Assert.True(await WaitUntilAsync(() => system.Conveyor.Step is NgConveyorState.Full,
                    TimeSpan.FromSeconds(1)));
                Assert.Equal(StationCylinderState.Down, system.Conveyor.ShuttleLift);
                Assert.Equal(NgConveyorState.Full, system.Conveyor.GetNextStep(false));
                Assert.True(system.Conveyor.AlarmRequired);
                Assert.False(system.Conveyor.IsReceiveAllowed);
                Assert.False(io.GetOutput(OutputIo.NgConveyorRun));
            }
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(inspection, conveyor).WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShuttleWaitsForCommandedReleaseAndRaisedOpenPickup(bool full)
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var io = system.Io;
        var transfer = system.Inspection;
        io.SetInputs((InputIo.NgConveyorPosition1Occupied, full), (InputIo.NgConveyorPosition2Occupied, full));
        io.SetInput(InputIo.NgCarrierDetected, true);
        Assert.False(transfer.IsTransferPending); // Presence alone never establishes pickup ownership.
        await transfer.ExecuteTransferAsync(InspectionStationState.PickingCarrier, CancellationToken.None);
        await transfer.MoveToAsync(new() { X = 10, Y = 10 });
        io.AutoResponseEnabled = false;
        io.SetInput(InputIo.NgShuttleCarrierDetected, true);
        Assert.True(transfer.IsTransferPending);
        Assert.True(transfer.IsRaised);
        Assert.Equal(NgTransferGripperState.Closed, transfer.Gripper);

        var lowering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.OutputChanged += (output, on) =>
        {
            if (output != OutputIo.NgShuttleDown || !on)
                return;
            Assert.False(transfer.IsTransferPending);
            Assert.True(transfer.IsRaised);
            Assert.Equal(NgTransferGripperState.Open, transfer.Gripper);
            lowering.TrySetResult();
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = system.Conveyor.RunAsync(stop.Token);
        try
        {
            Assert.Equal(NgConveyorState.WaitingForTransferRelease, system.Conveyor.Step);
            Assert.False(io.GetOutput(OutputIo.NgShuttleDown));
            await Assert.ThrowsAsync<MotionInterlockException>(() => system.Conveyor.SetShuttleDownAsync(true));

            // Unexpected Open feedback is not a commanded handoff.
            io.SetInputs((InputIo.NgCarrierGripperClosed, false), (InputIo.NgCarrierGripperOpen, true));
            Assert.True(transfer.IsTransferPending);
            Assert.Equal(NgConveyorState.WaitingForTransferRelease, system.Conveyor.Step);
            Assert.False(io.GetOutput(OutputIo.NgShuttleDown));

            io.SetInputs((InputIo.NgCarrierPickupUp, false), (InputIo.NgCarrierPickupDown, true));
            await transfer.SetGripperOpenAsync(true, stop.Token);
            var placing = transfer.SetLiftUpAsync(true, stop.Token);
            Assert.False(transfer.IsTransferPending); // Only the completed release command clears it.
            Assert.False(placing.IsCompleted);
            Assert.Equal(NgConveyorState.WaitingForTransferRelease, system.Conveyor.Step);

            // Contradictory gripper feedback must still block even after release and ascent.
            io.SetInput(InputIo.NgCarrierGripperClosed, true);
            io.SetInputs((InputIo.NgCarrierPickupDown, false), (InputIo.NgCarrierPickupUp, true));
            await placing.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(NgConveyorState.WaitingForTransferRelease, system.Conveyor.Step);
            Assert.False(io.GetOutput(OutputIo.NgShuttleDown));
            io.SetInput(InputIo.NgCarrierGripperClosed, false);
            await lowering.Task.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task ShuttleReceiveChangeWakesWaitingInspectionTransfer()
    {
        var system = await CreateAsync();
        using var motion = system.Motion;
        var io = system.Io;
        io.SetInput(InputIo.NgConveyorPosition1Occupied, true);
        io.SetInput(InputIo.NgCarrierEjectButton, true);
        Assert.False(system.Conveyor.IsReceiveAllowed);
        var lowering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.NgCarrierPickupDown && on)
                lowering.TrySetResult();
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = system.Inspection.RunAsync(stop.Token);
        try
        {
            Assert.False(run.IsCompleted);
            Assert.False(io.GetOutput(OutputIo.NgCarrierPickupDown));
            var assembly = system.Inspection.Station.GetAssembly(HeatSinkSlot.HeatSink1);
            assembly.PcbBarcode = null;
            assembly.CompleteInspection();
            system.Inspection.Station.Complete(system.Inspection.Station.CurrentJob);
            // No transfer or carrier sensor changes: releasing the button alone must wake the loop.
            io.SetInput(InputIo.NgCarrierEjectButton, false);
            Assert.True(system.Conveyor.IsReceiveAllowed);
            await lowering.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    private static async Task<(VirtualIoService Io, VirtualMotionService Motion, InspectionStation Inspection,
        NgCarrierConveyor Conveyor)> CreateAsync(UnitSettings? units = null)
    {
        var io = new VirtualIoService(Outputs(new NgCarrierTransferHardwareSettings(),
            new NgShuttleHardwareSettings(), new NgConveyorHardwareSettings(),
            new InspectionStationHardwareSettings(), new ConveyorHardwareSettings()), new());
        io.Initialize();
        units ??= new UnitSettings { MainConveyor = false };
        var settings = new NgCarrierTransferSettings
        {
            CarrierPickupPosition = new(),
            WaitingPosition = new(),
            ShuttlePlacePosition = new() { X = 10, Y = 10 },
        };
        var motionSettings = new InspectionGantrySettings();
        var operations = new OperationCancellation();
        var motion = new VirtualMotionService(motionSettings.Motion, operations, hasZ: false);
        motion.Initialize();
        await motion.HomeAsync(MotionAxis.X, 1_000);
        await motion.HomeAsync(MotionAxis.Y, 1_000);
        var work = BackupPlateStation.CreateInspection(io);
        var conveyor = new NgCarrierConveyor(io, new(), units);
        var recipes = new RecipeManager(OpenMachineStore(), new());
        var inspection = new InspectionStation(
            work,
            motion,
            new MotionStatus(motion),
            conveyor,
            motionSettings,
            settings,
            io,
            units,
            new VirtualCamera(() => (0, 0, 0), () => []),
            new VirtualLightController(),
            new(),
            recipes, VirtualTestSupport.CreateHeightController(), new() { PortName = "Virtual" });
        io.SetInput(InputIo.InspectionHeatSink1Present, true);
        await inspection.Station.SeatAsync(CancellationToken.None);
        return (io, motion, inspection, conveyor);
    }
}
