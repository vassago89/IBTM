using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IBTM.BackupPlate;
using IBTM.Core;
using IBTM.Device;
using IBTM.PcbPlacement;
using IBTM.Storage;
using Xunit;
using static IBTM.Virtual.Tests.VirtualTestSupport;

namespace IBTM.Virtual.Tests;

public sealed class PcbPlacementStateSafetyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiptRetractsEmptyIpmSupportBeforeApproaching(bool confirmRetraction)
    {
        using var rig = new PlacementRig(vacuumTimeout: 1_000);
        await rig.InitializeAsync();
        await rig.Placer.SetIpmSupportAsync(true);
        rig.Io.AutoResponseEnabled = false;
        var moved = false;
        rig.Motion.MovingChanged += moving => moved |= moving;
        var retracting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PcbPlacementIpmSupport && !on)
                retracting.TrySetResult();
        };
        rig.Motion.PositionChanged += (x, y, z) =>
        {
            if (z == rig.Settings.ReceiveZ)
                rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receipt = rig.Placer.PrepareHandoffAsync(timeout.Token);
        await retracting.Task.WaitAsync(timeout.Token);
        Assert.False(receipt.IsCompleted);
        Assert.False(moved);
        Assert.False(rig.Io.GetOutput(OutputIo.PcbPlacementVacuumEjector));
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);

        if (confirmRetraction)
        {
            rig.Io.SetInputs(
                (InputIo.PcbPlacementIpmSupportEngaged, false),
                (InputIo.PcbPlacementIpmSupportRetracted, true));
            rig.Io.AutoResponseEnabled = true;
            await receipt;
            Assert.True(moved);
            Assert.True(rig.Placer.IsIpmSupportEngaged);
            Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);
        }
        else
        {
            await Assert.ThrowsAsync<IoTimeoutException>(() => receipt);
            Assert.False(moved);
            Assert.False(rig.Io.GetOutput(OutputIo.PcbPlacementVacuumEjector));
            Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewHandoffDoesNotReleaseSupportedPcbWithoutVacuum(bool startRun)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.Placer.SetIpmSupportAsync(true);
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        Assert.False(rig.Io.GetInput(InputIo.PcbPlacementVacuumDetected));
        var moved = false;
        var outputChanged = false;
        rig.Motion.MovingChanged += moving => moved |= moving;
        rig.Io.OutputChanged += (output, on) => outputChanged = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAsync<InvalidOperationException>(() => startRun
            ? rig.Placer.RunAsync(timeout.Token)
            : rig.Placer.PrepareHandoffAsync(timeout.Token));

        Assert.False(moved);
        Assert.False(outputChanged);
        Assert.True(rig.Io.GetOutput(OutputIo.PcbPlacementIpmSupport));
        Assert.True(rig.Placer.IsIpmSupportEngaged);
        Assert.False(rig.Work.Completed);
    }

    [Fact]
    public async Task ReceiptWaitsForIpmSupportBeforeAllowingSupplyRelease()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        rig.Io.AutoResponseEnabled = false;
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        var engaging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PcbPlacementIpmSupport && on)
                engaging.TrySetResult();
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receipt = rig.Placer.PrepareHandoffAsync(timeout.Token);
        await engaging.Task.WaitAsync(timeout.Token);
        Assert.True(rig.Placer.PcbSecured);
        Assert.False(receipt.IsCompleted);
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);

        rig.Io.SetInput(InputIo.PcbPlacementIpmSupportEngaged, true);
        Assert.Null(rig.Placer.IsIpmSupportEngaged);
        Assert.False(receipt.IsCompleted);
        rig.Io.SetInput(InputIo.PcbPlacementIpmSupportRetracted, false);
        await receipt;
        Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);

        rig.Io.SetInput(InputIo.PcbPlacementIpmSupportEngaged, false);
        Assert.Null(rig.Placer.IsIpmSupportEngaged);
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlacementKeepsIpmSupportDuringDepartureAndRetractsBeforeTargetTravel(bool confirmRetraction)
    {
        using var rig = new PlacementRig(vacuumTimeout: 1_000);
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        var movedToTarget = false;
        rig.Motion.MovingChanged += moving =>
        {
            if (!moving)
                return;
            if (rig.Placer.Phase == PcbPlacementState.PreparingPlacement)
                Assert.True(rig.Placer.IsIpmSupportEngaged);
            else
            {
                Assert.False(rig.Placer.IsIpmSupportEngaged);
                movedToTarget = true;
            }
        };
        await rig.Placer.ExecuteStepAsync(PcbPlacementState.PreparingPlacement, HeatSinkSlot.HeatSink1, CancellationToken.None);
        Assert.True(rig.Placer.IsIpmSupportEngaged);
        var departure = (rig.Settings.HandoffPosition.X, rig.Position.Y, rig.Settings.HandoffPosition.Z);
        rig.Io.AutoResponseEnabled = false;
        var retracting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lowered = false;
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PcbPlacementIpmSupport && !on)
            {
                Assert.Equal(departure, rig.Motion.Position);
                Assert.False(rig.Motion.IsMoving);
                retracting.TrySetResult();
            }
            if (output == OutputIo.PcbPlacementHandlerDown && on)
            {
                Assert.False(rig.Placer.IsIpmSupportEngaged);
                Assert.Equal((rig.Position.X, rig.Position.Y, rig.Position.Z), rig.Motion.Position);
                lowered = true;
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var placement = rig.Placer.ExecuteStepAsync(PcbPlacementState.PlacingPcb, HeatSinkSlot.HeatSink1, timeout.Token);
        await retracting.Task.WaitAsync(timeout.Token);
        Assert.False(movedToTarget);
        Assert.False(lowered);
        Assert.False(placement.IsCompleted);
        Assert.True(rig.Io.GetOutput(OutputIo.PcbPlacementVacuumEjector));

        if (confirmRetraction)
        {
            rig.Io.AutoResponseEnabled = true;
            rig.Io.SetInputs(
                (InputIo.PcbPlacementIpmSupportEngaged, false),
                (InputIo.PcbPlacementIpmSupportRetracted, true));
            await placement;
            Assert.True(movedToTarget);
            Assert.True(lowered);
            Assert.True(Assert.Single(rig.Work.Assemblies).IsPlacementCompleted);
        }
        else
        {
            await Assert.ThrowsAsync<IoTimeoutException>(() => placement);
            Assert.False(movedToTarget);
            Assert.Equal(departure, rig.Motion.Position);
            Assert.False(lowered);
            Assert.Equal(StationCylinderState.Up, rig.Placer.Lift);
            Assert.True(rig.Io.GetOutput(OutputIo.PcbPlacementVacuumEjector));
            Assert.Empty(rig.Work.Assemblies);
        }
    }

    [Fact]
    public async Task IpmDelayAppliesOnlyToDownCommand()
    {
        using var rig = new PlacementRig();
        rig.Settings.IpmDelaySeconds = 0.1;
        rig.Io.AutoResponseEnabled = false;
        Assert.Null(rig.Io.GetOutputFeedback(OutputIo.PcbPlacementIpmDown));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var elapsed = Stopwatch.StartNew();
        var operation = rig.Placer.SetIpmDownAsync(true, stop.Token);
        Assert.True(rig.Io.GetOutput(OutputIo.PcbPlacementIpmDown));
        Assert.False(operation.IsCompleted);

        await operation;
        Assert.True(elapsed.ElapsedMilliseconds >= 90);

        var raise = rig.Placer.SetIpmDownAsync(false, stop.Token);
        Assert.True(raise.IsCompletedSuccessfully);
        Assert.False(rig.Io.GetOutput(OutputIo.PcbPlacementIpmDown));
        await raise;

        rig.Settings.IpmDelaySeconds = 0;
        var immediate = rig.Placer.SetIpmDownAsync(true, stop.Token);
        Assert.True(immediate.IsCompletedSuccessfully);
        Assert.True(rig.Io.GetOutput(OutputIo.PcbPlacementIpmDown));
        await immediate;
    }

    [Fact]
    public async Task IpmDelayCanBeCancelledAfterOutput()
    {
        using var rig = new PlacementRig();
        rig.Settings.IpmDelaySeconds = 10;
        rig.Io.AutoResponseEnabled = false;
        using var stop = new CancellationTokenSource();

        var operation = rig.Placer.SetIpmDownAsync(true, stop.Token);
        Assert.False(operation.IsCompleted);
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(rig.Io.GetOutput(OutputIo.PcbPlacementIpmDown));
    }

    [Fact]
    public async Task CancelledLiftDoesNotReportMovingAxesOrLowerHandler()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        using var jogStop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var jogging = rig.Placer.JogAsync(MotionAxis.X, 1, jogStop.Token);
        try
        {
            Assert.True(rig.Motion.IsMoving);
            var lowered = false;
            rig.Io.OutputChanged += (output, value) =>
                lowered |= output == OutputIo.PcbPlacementHandlerDown && value;
            using var stop = new CancellationTokenSource();
            stop.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Placer.SetLiftDownAsync(true, stop.Token));

            Assert.False(lowered);
            await Assert.ThrowsAsync<MotionInterlockException>(() => rig.Placer.SetLiftDownAsync(true));
        }
        finally
        {
            jogStop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => jogging);
        }
    }

    [Fact]
    public async Task DepartureClearRemainsAvailableUntilSupplyAcknowledges()
    {
        using var rig = new PlacementRig(acknowledgeDeparture: false);
        await rig.InitializeAsync();
        rig.Placer.StepChanged += () =>
        {
            if (rig.Placer.Step is PcbPlacementState.ReceivingPcb)
                rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
            if (rig.Placer.Step is PcbPlacementState.WaitingForSupplyRelease)
                rig.Supply.Handoff = PcbSupplyHandoff.Released;
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var departing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var departureMoves = 0;
        rig.Motion.PositionChanged += (x, y, z) =>
        {
            if (rig.Placer.Phase != PcbPlacementState.PreparingPlacement)
                return;
            departureMoves++;
            Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
        };
        rig.Placer.Changed += () =>
        {
            if (rig.Placer.Handoff == PcbPlacementHandoff.Clear)
                departing.TrySetResult();
        };
        rig.Placer.StepChanged += () =>
        {
            if (rig.Placer.Step is PcbPlacementState.PlacingPcb)
                stop.Cancel();
        };
        var run = rig.Placer.RunAsync(stop.Token);
        try
        {
            await departing.Task.WaitAsync(stop.Token);
            Assert.False(run.IsCompleted);
            Assert.True(departureMoves > 0);
            Assert.Equal(PcbPlacementState.WaitingForSupplyDeparture, rig.Placer.Phase);
            Assert.Equal(rig.Position.Y, rig.Motion.Position.Y);
            Assert.Equal(rig.Settings.HandoffPosition.X, rig.Motion.Position.X);
            Assert.True(rig.Placer.PcbSecured);
            Assert.Equal(PcbPlacementHandoff.Clear, rig.Placer.Handoff);

            rig.Supply.Handoff = PcbSupplyHandoff.Unavailable;
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            stop.Cancel();
            await run;
        }
        Assert.Equal(PcbPlacementState.PlacingPcb, rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1));
    }

    [Fact]
    public async Task StartReachesStandbyWithPcbDetectedWithoutVacuumOrSupply()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.Placer.MoveAxisAsync(MotionAxis.Y, rig.Settings.HandoffPosition.Y);
        await rig.Placer.MoveAxisAsync(MotionAxis.Z, rig.Settings.ReceiveZ!.Value);
        rig.Supply.Handoff = PcbSupplyHandoff.Unavailable;
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        Assert.False(rig.Io.GetInput(InputIo.PcbPlacementVacuumDetected));
        var pressed = false;
        rig.Io.OutputChanged += (output, on) => pressed |= output == OutputIo.PcbPlacementIpmDown && on;
        var horizontalBeforeStandbyZ = false;
        rig.Motion.PositionChanged += (x, y, z) =>
            horizontalBeforeStandbyZ |= (x != 0 || y != rig.Settings.HandoffPosition.Y)
                && z != rig.Settings.HandoffPosition.Z;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var reachedStandby = false;
        rig.Placer.StepChanged += () =>
        {
            if (rig.Placer.Step is PcbPlacementState.WaitingForCarrier)
            {
                reachedStandby = true;
                stop.Cancel();
            }
        };

        await rig.Placer.RunAsync(stop.Token);

        Assert.True(reachedStandby);
        Assert.False(horizontalBeforeStandbyZ);
        Assert.Equal(rig.Settings.HandoffPosition.Z, rig.Motion.Position.Z);
        Assert.Equal(rig.Settings.HandoffPosition.X, rig.Motion.Position.X);
        Assert.Equal(rig.Position.Y, rig.Motion.Position.Y);
        Assert.Equal(StationCylinderState.Up, rig.Placer.Lift);
        Assert.False(pressed);
        Assert.Equal(PlacementPcbState.Detected, rig.Placer.Pcb);
        Assert.False(rig.Work.Completed);
        Assert.Empty(rig.Work.Assemblies);
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandoffWaitsAtStandbyUntilSupplyIsHolding(bool supplyEnabled)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.Placer.MoveAxisAsync(MotionAxis.X, rig.Settings.HandoffPosition.X);
        await rig.Placer.MoveAxisAsync(MotionAxis.Y, rig.Position.Y);
        rig.Io.SetOutput(OutputIo.PcbPlacementIpmDown, false);
        rig.Units.PcbSupply = supplyEnabled;
        rig.Supply.Handoff = PcbSupplyHandoff.Unavailable;
        var standby = rig.Motion.Position;
        var moved = false;
        var pressed = false;
        rig.Motion.MovingChanged += moving => moved |= moving;
        rig.Io.OutputChanged += (output, on) =>
            pressed |= output == OutputIo.PcbPlacementIpmDown && on;

        Assert.False(await rig.Placer.ExecuteStepAsync(
            PcbPlacementState.MovingToHandoff, HeatSinkSlot.HeatSink1, CancellationToken.None));
        await Assert.ThrowsAsync<MotionInterlockException>(() => rig.Placer.PrepareHandoffAsync());

        Assert.False(moved);
        Assert.False(pressed);
        Assert.Equal(standby, rig.Motion.Position);
        Assert.Equal(PcbPlacementState.MovingToHandoff, rig.Placer.Phase);
        Assert.Empty(rig.Work.Assemblies);
        Assert.False(rig.Work.Completed);

        rig.Units.PcbSupply = true;
        rig.Supply.Handoff = PcbSupplyHandoff.Holding;
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        await rig.Placer.ExecuteStepAsync(
            PcbPlacementState.MovingToHandoff, HeatSinkSlot.HeatSink1, CancellationToken.None);

        Assert.Equal(PcbPlacementState.WaitingForSupplyRelease, rig.Placer.Phase);
        Assert.Equal(rig.Settings.HandoffPosition.Y, rig.Motion.Position.Y);
    }

    [Fact]
    public async Task ReceiptWaitsForASeatedCarrierEvenWhenSupplyIsHolding()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.Placer.MoveAxisAsync(MotionAxis.X, rig.Settings.HandoffPosition.X);
        await rig.Placer.MoveAxisAsync(MotionAxis.Y, rig.Position.Y);
        rig.Io.SetInput(InputIo.PcbPlacementHeatSink1Present, false);
        var standby = rig.Motion.Position;
        var moved = false;
        var vacuumStarted = false;
        rig.Motion.MovingChanged += moving => moved |= moving;
        rig.Io.OutputChanged += (output, on) =>
            vacuumStarted |= output == OutputIo.PcbPlacementVacuumEjector && on;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        Assert.False(await rig.Placer.ExecuteStepAsync(
            rig.Placer.GetNextStep(null), null, stop.Token));
        Assert.Equal(PcbPlacementState.WaitingForCarrier, rig.Placer.Phase);
        Assert.False(moved);
        Assert.False(vacuumStarted);

        rig.Io.SetInput(InputIo.PcbPlacementHeatSink1Present, true);
        await ((IIoService)rig.Io).SetOutputAndWaitAsync(OutputIo.PcbPlacementBackupPlateUp, false, stop.Token);
        Assert.False(await rig.Placer.ExecuteStepAsync(
            rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, stop.Token));
        Assert.Equal(standby, rig.Motion.Position);
        Assert.False(moved);
        Assert.False(vacuumStarted);

        await rig.Work.SeatAsync(stop.Token);
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        Assert.True(await rig.Placer.ExecuteStepAsync(
            rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, stop.Token));
        Assert.True(moved);
        Assert.True(vacuumStarted);
        Assert.True(rig.Placer.PcbSecured);
        Assert.Equal(PcbPlacementState.WaitingForSupplyRelease, rig.Placer.Phase);
    }

    [Fact]
    public async Task CarrierLossDuringHandoffApproachStopsBeforeVacuum()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        var lost = false;
        var vacuumStarted = false;
        rig.Motion.PositionChanged += (x, y, z) =>
        {
            if (!lost && rig.Placer.Phase == PcbPlacementState.MovingToHandoff && rig.Motion.IsMovingHorizontal)
            {
                lost = true;
                rig.Io.SetInput(InputIo.PcbPlacementHeatSink1Present, false);
            }
        };
        rig.Io.OutputChanged += (output, on) =>
            vacuumStarted |= output == OutputIo.PcbPlacementVacuumEjector && on;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAsync<MotionInterlockException>(() => rig.Placer.RunAsync(stop.Token));

        Assert.True(lost);
        Assert.False(vacuumStarted);
        Assert.False(rig.Motion.IsMoving);
        Assert.Equal(PcbSupplyHandoff.Holding, rig.Supply.Handoff);
        Assert.Empty(rig.Work.Assemblies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlacementCompletesOnlyAfterReturningXAtStandbyZ(bool cancelReturn)
    {
        using var rig = new PlacementRig();
        Assert.Null(rig.Work.LastCycleSeconds);
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await rig.Placer.ExecuteStepAsync(
            PcbPlacementState.PreparingPlacement, HeatSinkSlot.HeatSink1, stop.Token);
        await rig.Placer.ExecuteStepAsync(
            PcbPlacementState.PlacingPcb, HeatSinkSlot.HeatSink1, stop.Token);
        Assert.Single(rig.Work.Assemblies);
        Assert.False(rig.Work.Completed);
        Assert.Equal(PcbPlacementState.Retracting, rig.Placer.Phase);
        Assert.Null(rig.Work.LastCycleSeconds);
        var returningX = false;
        var completedBeforeArrival = false;
        rig.Work.Changed += () => completedBeforeArrival |= rig.Work.Completed
            && (rig.Motion.IsMoving || rig.Motion.Position.X != rig.Settings.HandoffPosition.X
                || rig.Motion.Position.Z != rig.Settings.HandoffPosition.Z);
        rig.Motion.MovingChanged += moving =>
        {
            if (moving && rig.Motion.Position.Z == rig.Settings.HandoffPosition.Z
                && rig.Motion.Position.X != rig.Settings.HandoffPosition.X)
            {
                returningX = true;
                Assert.False(rig.Work.Completed);
                Assert.Equal(rig.Position.Y, rig.Motion.Position.Y);
                if (cancelReturn)
                    stop.Cancel();
            }
        };

        var retracting = rig.Placer.ExecuteStepAsync(PcbPlacementState.Retracting, null, stop.Token);
        if (cancelReturn)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retracting);
        else
            await retracting;

        Assert.True(returningX);
        Assert.False(completedBeforeArrival);
        Assert.Equal(!cancelReturn, rig.Work.Completed);
        if (cancelReturn)
            Assert.Null(rig.Work.LastCycleSeconds);
        else
            Assert.True(rig.Work.LastCycleSeconds > 0);
        Assert.Equal(rig.Position.Y, rig.Motion.Position.Y);
        Assert.Equal(rig.Settings.HandoffPosition.Z, rig.Motion.Position.Z);
        if (!cancelReturn)
            Assert.Equal(rig.Settings.HandoffPosition.X, rig.Motion.Position.X);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CarrierRemovalAndReplacementStopsPlacementWithoutResettingItsWork(bool duringRetraction)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        rig.Supply.Handoff = duringRetraction ? PcbSupplyHandoff.Holding : PcbSupplyHandoff.Unavailable;
        var job = rig.Work.CurrentJob;
        var changed = false;
        void ReplaceCarrier()
        {
            changed = true;
            rig.Io.SetInput(InputIo.PcbPlacementHeatSink1Present, false);
            rig.Io.SetInput(InputIo.PcbPlacementHeatSink1Present, true);
        }
        rig.Placer.Trace += message =>
        {
            if (!duringRetraction && !changed && message.StartsWith("Waiting for feedback / work change:"))
                ReplaceCarrier();
        };
        rig.Placer.StepChanged += () =>
        {
            switch (rig.Placer.Step)
            {
                case PcbPlacementState.ReceivingPcb:
                    rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
                    break;
                case PcbPlacementState.WaitingForSupplyRelease:
                    rig.Supply.Handoff = PcbSupplyHandoff.Released;
                    break;
                case PcbPlacementState.Retracting when duringRetraction && !changed && rig.Work.Assemblies.Any():
                    ReplaceCarrier();
                    break;
            }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<MotionInterlockException>(() => rig.Placer.RunAsync(stop.Token));

        Assert.True(changed);
        Assert.False(stop.IsCancellationRequested);
        Assert.True(rig.Work.CarrierSeated);
        Assert.Same(job, rig.Work.CurrentJob);
        Assert.Equal(duringRetraction ? 1 : 0, rig.Work.Assemblies.Count());
        Assert.False(rig.Work.Completed);
        Assert.False(rig.Motion.IsMoving);
        Assert.False(rig.Placer.IsRunning);
    }

    [Fact]
    public async Task NewRunRequiresManualRemovalAndStartsAtFirstTarget()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        var assembly = rig.Work.GetAssembly(HeatSinkSlot.HeatSink1);
        var commanded = false;
        rig.Motion.MovingChanged += moving => commanded |= moving;
        rig.Io.OutputChanged += (output, value) => commanded = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Placer.RunAsync());
        Assert.False(commanded);
        Assert.True(rig.Placer.PcbSecured);

        await rig.Placer.SetVacuumAsync(false);
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        rig.Placer.StepChanged += () =>
        {
            if (rig.Placer.Step is PcbPlacementState.MovingToHandoff)
                stop.Cancel();
        };
        await rig.Placer.RunAsync(stop.Token);
        Assert.Equal(PcbPlacementState.MovingToHandoff, rig.Placer.Phase);
        Assert.Equal(HeatSinkSlot.HeatSink1, rig.Placer.TargetHeatSink);
        Assert.Same(assembly, Assert.Single(rig.Work.Assemblies));
        Assert.False(rig.Work.Completed);
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartRetainsConfirmedPlacementAndOnlyProcessesRemainingTargets(bool secondPresent)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        rig.Io.SetInput(InputIo.PcbPlacementHeatSink2Present, secondPresent);
        await rig.ReceiveAsync();
        await rig.Placer.ExecuteStepAsync(PcbPlacementState.PreparingPlacement, HeatSinkSlot.HeatSink1, CancellationToken.None);
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PcbPlacementVacuumEjector && !on)
                rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, false);
        };
        await rig.Placer.ExecuteStepAsync(PcbPlacementState.PlacingPcb, HeatSinkSlot.HeatSink1, CancellationToken.None);
        var job = rig.Work.CurrentJob;
        var assembly = Assert.Single(rig.Work.Assemblies);
        Assert.True(assembly.IsPlacementCompleted);
        Assert.False(rig.Work.Completed); // Interrupted before the final standby return.

        var receivedAgain = false;
        rig.Io.OutputChanged += (output, on) =>
            receivedAgain |= output == OutputIo.PcbPlacementVacuumEjector && on;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var reachedExpectedStep = false;
        rig.Placer.StepChanged += () =>
        {
            if (secondPresent ? rig.Placer.Step is PcbPlacementState.MovingToHandoff : rig.Work.Completed)
            {
                reachedExpectedStep = true;
                stop.Cancel();
            }
        };

        await rig.Placer.RunAsync(stop.Token);

        Assert.True(reachedExpectedStep);
        Assert.False(receivedAgain);
        Assert.Same(job, rig.Work.CurrentJob);
        Assert.Same(assembly, Assert.Single(rig.Work.Assemblies));
        Assert.True(assembly.IsPlacementCompleted);
        Assert.Equal(secondPresent ? HeatSinkSlot.HeatSink2 : (HeatSinkSlot?)null, rig.Placer.TargetHeatSink);
        Assert.Equal(!secondPresent, rig.Work.Completed);
        Assert.Equal(rig.Settings.HandoffPosition.Z, rig.Motion.Position.Z);
        Assert.Equal(rig.Settings.HandoffPosition.X, rig.Motion.Position.X);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledRunClearsThePreviousHandoff(bool holdingPcb)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        if (holdingPcb)
            await rig.ReceiveAsync();
        rig.Units.PcbPlacement = false;
        var commanded = false;
        rig.Motion.MovingChanged += moving => commanded |= moving;
        rig.Io.OutputChanged += (output, value) => commanded = true;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        rig.Placer.Trace += message =>
        {
            if (message.StartsWith("PcbPlacer: Disabled "))
            {
                Assert.Equal(PcbPlacementState.Disabled, rig.Placer.Step);
                stop.Cancel();
            }
        };

        await rig.Placer.RunAsync(stop.Token);

        Assert.False(commanded);
        Assert.Null(rig.Placer.Step);
        Assert.Equal(!holdingPcb, rig.Work.Completed);
        rig.Units.PcbPlacement = true;
        Assert.Equal(PcbPlacementState.WaitingForCarrier, rig.Placer.Phase);
        Assert.Equal(holdingPcb ? PcbPlacementState.MovingToHandoff : PcbPlacementState.WaitingForCarrier,
            rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1));
    }

    [Fact]
    public async Task SelectingNextPhaseDoesNotReleaseHandoffOrStartMotion()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        var commanded = false;
        rig.Motion.MovingChanged += moving => commanded |= moving;
        rig.Io.OutputChanged += (output, value) => commanded = true;

        var step = rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1);

        Assert.Equal(PcbPlacementState.PreparingPlacement, step);
        Assert.Equal(PcbPlacementState.WaitingForSupplyRelease, rig.Placer.Phase);
        Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Placer.ExecuteStepAsync(
            step, HeatSinkSlot.HeatSink1, stop.Token));
        Assert.Equal(PcbPlacementState.WaitingForSupplyRelease, rig.Placer.Phase);
        Assert.False(commanded);
    }

    [Fact]
    public async Task ReadingUnavailableHandoffDoesNotChangeItsCompletedPhase()
    {
        using var rig = new PlacementRig(probeFeedback: true);
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        var phase = rig.Placer.Phase;
        var changes = 0;
        rig.Placer.Changed += () => changes++;

        rig.FeedbackProbe!.OverrideState = (_, state) => state with { InPosition = false };
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
        rig.FeedbackProbe.OverrideState = null;

        Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);
        Assert.Equal(phase, rig.Placer.Phase);
        Assert.Null(rig.Placer.Step);
        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task RestartInitializationPreservesConfirmedHandoff()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);

        rig.Motion.Stop();
        rig.Motion.Initialize();

        Assert.Equal(PcbPlacementState.WaitingForSupplyRelease, rig.Placer.Phase);
        Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);
    }

    [Theory]
    [InlineData(OutputIo.PcbPlacementVacuumEjector)]
    [InlineData(OutputIo.PcbPlacementIpmSupport)]
    public async Task ReceiptStopsOnPcbLossBeforeSupplyRelease(OutputIo loseAt)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output == loseAt && on)
                rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, false);
        };

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Placer.ExecuteStepAsync(
            PcbPlacementState.ReceivingPcb, HeatSinkSlot.HeatSink1, stop.Token));

        Assert.Equal(PcbPlacementState.ReceivingPcb, rig.Placer.Phase);
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
        Assert.Equal(rig.Settings.ReceiveZ, rig.Motion.Position.Z);
        Assert.Equal(loseAt == OutputIo.PcbPlacementIpmSupport, rig.Io.GetOutput(OutputIo.PcbPlacementIpmSupport));
        Assert.Empty(rig.Work.Assemblies);
    }

    [Fact]
    public async Task HeldPcbHandoffReflectsCurrentAxisAlarmFeedback()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);

        rig.Motion.SetAlarm(MotionAxis.Y, true);
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
        rig.Motion.SetAlarm(MotionAxis.Y, false);
        Assert.True(VirtualTestSupport.IsAt(rig.Placer.Motion.Feedback, new() { X = 50, Y = 10, Z = 12 }));
        Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);
    }

    [Fact]
    public async Task VacuumWithoutPcbAwayFromSupportsDoesNotRestartByMovingOrReleasing()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.Placer.MoveToXYAsync(new() { X = 30, Y = 20, Z = 8 });
        await rig.Placer.SetVacuumAsync(true);
        Assert.Equal(PlacementPcbState.None, rig.Placer.Pcb);
        var commanded = false;
        rig.Motion.MovingChanged += moving => commanded |= moving;
        rig.Io.OutputChanged += (output, on) => commanded = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Placer.ExecuteStepAsync(rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, timeout.Token));
        Assert.False(commanded);
        Assert.True(rig.Io.GetInput(InputIo.PcbPlacementVacuumDetected));
        Assert.Empty(rig.Work.Assemblies);
    }

    [Theory]
    [InlineData(PcbPlacementState.PreparingPlacement, InputIo.PcbPlacementVacuumDetected)]
    [InlineData(PcbPlacementState.PlacingPcb, InputIo.PcbPlacementPcbDetected)]
    public async Task NormalPlacementStopsOnGripLossBeforeRelease(PcbPlacementState expected, InputIo lostInput)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        if (expected == PcbPlacementState.PlacingPcb)
        {
            await rig.Placer.ExecuteStepAsync(
                rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, CancellationToken.None);
            rig.Supply.Handoff = PcbSupplyHandoff.Unavailable;
        }
        Assert.Equal(expected == PcbPlacementState.PreparingPlacement
            ? PcbPlacementState.WaitingForSupplyRelease : PcbPlacementState.PlacingPcb, rig.Placer.Phase);
        var lost = false;
        var lowered = false;
        var released = false;
        rig.Motion.PositionChanged += (x, y, z) =>
        {
            if (!lost && rig.Motion.IsMoving
                && (expected == PcbPlacementState.PreparingPlacement ? z < 11.9 : x > 50.1))
            {
                lost = true;
                rig.Io.SetInput(lostInput, false);
            }
        };
        rig.Io.OutputChanged += (output, on) =>
        {
            lowered |= output == OutputIo.PcbPlacementHandlerDown && on;
            released |= output == OutputIo.PcbPlacementVacuumEjector && !on;
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Placer.ExecuteStepAsync(rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, timeout.Token));
        Assert.True(lost);
        Assert.False(rig.Motion.IsMoving);
        Assert.False(lowered);
        Assert.False(released);
        Assert.Empty(rig.Work.Assemblies);
    }

    [Fact]
    public async Task PlacementStopsBeforeDescentWhenItsHeatSinkDisappears()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        rig.Io.SetInput(InputIo.PcbPlacementHeatSink2Present, true);
        await rig.ReceiveAsync();
        await rig.Placer.ExecuteStepAsync(
            PcbPlacementState.PreparingPlacement, HeatSinkSlot.HeatSink1, default);
        rig.Supply.Handoff = PcbSupplyHandoff.Unavailable;
        var startingX = rig.Motion.Position.X;
        var lost = false;
        var lowered = false;
        var released = false;
        rig.Motion.PositionChanged += (x, y, z) =>
        {
            if (!lost && x > startingX + 0.1)
            {
                lost = true;
                rig.Io.SetInput(InputIo.PcbPlacementHeatSink1Present, false);
            }
        };
        rig.Io.OutputChanged += (output, on) =>
        {
            lowered |= output == OutputIo.PcbPlacementHandlerDown && on;
            released |= output == OutputIo.PcbPlacementVacuumEjector && !on;
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Placer.ExecuteStepAsync(
            PcbPlacementState.PlacingPcb,
            HeatSinkSlot.HeatSink1, stop.Token));

        Assert.True(lost);
        Assert.True(rig.Work.CarrierSeated);
        Assert.False(rig.Motion.IsMoving);
        Assert.False(lowered);
        Assert.False(released);
        Assert.Empty(rig.Work.Assemblies);
    }

    [Fact]
    public async Task MachineStopDuringPreparationKeepsGripAndBlocksRestart()
    {
        var operations = new OperationCancellation();
        using var rig = new PlacementRig(operations: operations);
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        var moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Motion.PositionChanged += (x, y, z) =>
        {
            if (rig.Motion.IsMoving && z < 11.9)
                moving.TrySetResult();
        };
        using var command = operations.TryBegin();
        Assert.NotNull(command);
        var preparation = rig.Placer.ExecuteStepAsync(
            rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, command.Token);
        try
        {
            await moving.Task.WaitAsync(TimeSpan.FromSeconds(2));
            operations.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparation);
            Assert.True(rig.Placer.PcbSecured);
            Assert.True(rig.Io.GetOutput(OutputIo.PcbPlacementIpmSupport));
            Assert.True(rig.Placer.IsIpmSupportEngaged);
            Assert.False(rig.Motion.IsMoving);
            Assert.Empty(rig.Work.Assemblies);
        }
        finally
        {
            command.Cancel();
            await ((Task)preparation).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        command.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Placer.RunAsync());
        Assert.True(rig.Placer.PcbSecured);
        Assert.True(rig.Io.GetOutput(OutputIo.PcbPlacementIpmSupport));
    }

    [Fact]
    public async Task HandoffApproachStopsIfSupplyReadinessIsLost()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        rig.Supply.Handoff = PcbSupplyHandoff.Holding;
        var lost = false;
        rig.Motion.PositionChanged += (x, y, z) =>
        {
            if (!lost && rig.Motion.IsMovingHorizontal && x > 1)
            {
                lost = true;
                rig.Supply.Handoff = PcbSupplyHandoff.Unavailable;
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<MotionInterlockException>(
            () => rig.Placer.PrepareHandoffAsync(timeout.Token));
        Assert.True(lost);
        Assert.False(rig.Motion.IsMoving);
        Assert.Equal(0, rig.Motion.Position.Y);
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
    }

    [Fact]
    public async Task ReceiptMovesToHandoffXyBeforeDescending()
    {
        using var rig = new PlacementRig(acknowledgeDeparture: false);
        await rig.InitializeAsync();
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        await rig.Placer.MoveAxisAsync(MotionAxis.X, rig.Settings.HandoffPosition.X + 10);
        var descended = false;
        rig.Motion.PositionChanged += (x, y, z) =>
        {
            if (z <= rig.Settings.HandoffPosition.Z)
                return;
            descended = true;
            Assert.Equal(rig.Settings.HandoffPosition.X, x);
            Assert.Equal(rig.Settings.HandoffPosition.Y, y);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await rig.Placer.PrepareHandoffAsync(timeout.Token);
        Assert.True(descended);
        Assert.Equal(rig.Settings.ReceiveZ, rig.Motion.Position.Z);
        Assert.False(rig.Motion.IsMoving);
        Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);
    }

    [Fact]
    public async Task ReceiptWaitsForCurrentPcbPresenceBeforeStartingVacuum()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var scheduler = new ConcurrentExclusiveSchedulerPair();
        try
        {
            await Task.Factory.StartNew(async () =>
            {
                var receiving = rig.Placer.ExecuteStepAsync(
                    PcbPlacementState.ReceivingPcb, HeatSinkSlot.HeatSink1, stop.Token);
                try
                {
                    rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
                    rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, false);
                    await Task.Yield();
                    Assert.False(rig.Io.GetOutput(OutputIo.PcbPlacementVacuumEjector));
                    Assert.False(receiving.IsCompleted);

                    rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
                    await receiving;
                    Assert.True(rig.Placer.PcbSecured);
                }
                finally
                {
                    stop.Cancel();
                    await ((Task)receiving).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing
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

    [Fact]
    public async Task ReceiptStopsIfSupplyLosesHoldingDuringReceiveZ()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        var lost = false;
        rig.Motion.PositionChanged += (x, y, z) =>
        {
            if (!lost && rig.Motion.IsMoving && z > 8.1)
            {
                lost = true;
                rig.Supply.Handoff = PcbSupplyHandoff.Unavailable;
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<MotionInterlockException>(
            () => rig.Placer.ExecuteStepAsync(rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, timeout.Token));
        Assert.True(lost);
        Assert.False(rig.Motion.IsMoving);
        Assert.False(rig.Io.GetOutput(OutputIo.PcbPlacementVacuumEjector));
        Assert.Empty(rig.Work.Assemblies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiptAcceptsSupplyReleaseOnlyAfterConfirmedGrip(bool gripped)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output != OutputIo.PcbPlacementVacuumEjector || !on)
                return;
            rig.Io.SetInput(InputIo.PcbPlacementVacuumDetected, gripped);
            rig.Supply.Handoff = PcbSupplyHandoff.Released;
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var receiving = rig.Placer.ExecuteStepAsync(
            PcbPlacementState.MovingToHandoff, HeatSinkSlot.HeatSink1, stop.Token);
        if (gripped)
        {
            Assert.True(await receiving);
            Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);
            Assert.Equal(PcbPlacementState.WaitingForSupplyRelease, rig.Placer.Phase);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => receiving);
            Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
            Assert.Equal(PcbPlacementState.ReceivingPcb, rig.Placer.Phase);
        }
        Assert.False(rig.Motion.IsMoving);
        Assert.Empty(rig.Work.Assemblies);
    }

    [Fact]
    public async Task HeldPcbAtReceiveWithIpmUpCanLeaveAfterSupplyRelease()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        Assert.False(rig.Io.GetOutput(OutputIo.PcbPlacementIpmDown));
        Assert.Equal(PcbPlacementHandoff.Holding, rig.Placer.Handoff);
        Assert.Equal(PcbPlacementState.WaitingForSupplyRelease, rig.Placer.Phase);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.True(await rig.Placer.ExecuteStepAsync(
            rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, timeout.Token));
        Assert.Equal(rig.Settings.HandoffPosition.Z, rig.Motion.Position.Z);
        Assert.True(MotionServiceBase.IsSettled(rig.Placer.Motion.Feedback, MotionAxis.Y));
        Assert.Equal(rig.Position.Y, rig.Motion.Position.Y);
        Assert.Equal(50, rig.Motion.Position.X);
        Assert.True(rig.Placer.PcbSecured);
        Assert.False(rig.Io.GetOutput(OutputIo.PcbPlacementIpmDown));
        Assert.Equal(PcbPlacementHandoff.Unavailable, rig.Placer.Handoff);
    }

    [Fact]
    public async Task CompletedCarrierIsNotPlacedAgainOnStart()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        var job = rig.Work.CurrentJob;
        var assembly = rig.Work.GetAssembly(HeatSinkSlot.HeatSink1);
        rig.Work.Complete(job);
        var handledPcb = false;
        rig.Io.OutputChanged += (output, on) => handledPcb |= on
            && output is OutputIo.PcbPlacementHandlerDown or OutputIo.PcbPlacementVacuumEjector;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        rig.Placer.StepChanged += () =>
        {
            if (rig.Placer.Step is PcbPlacementState.WaitingForCarrier)
                stop.Cancel();
        };
        await rig.Placer.RunAsync(stop.Token);
        Assert.False(handledPcb);
        Assert.Equal(rig.Settings.HandoffPosition.X, rig.Motion.Position.X);
        Assert.Equal(rig.Settings.HandoffPosition.Z, rig.Motion.Position.Z);
        Assert.Equal(rig.Position.Y, rig.Motion.Position.Y);
        Assert.True(rig.Work.Completed);
        Assert.Same(job, rig.Work.CurrentJob);
        Assert.Same(assembly, Assert.Single(rig.Work.Assemblies));
    }

    [Fact]
    public async Task CompletedCarrierReturningDuringStepSelectionRemainsWaiting()
    {
        using var rig = new PlacementRig(probeInputs: true);
        await rig.InitializeAsync();
        var job = rig.Work.CurrentJob;
        rig.Work.Complete(job);
        await rig.Placer.ExecuteStepAsync(
            PcbPlacementState.WaitingForCarrier, HeatSinkSlot.HeatSink1, CancellationToken.None);
        rig.Io.SetInput(InputIo.PcbPlacementHeatSink1Present, false);
        rig.InputProbe!.BeforeInputRead = input =>
        {
            if (input != InputIo.PcbPlacementHeatSink2Present)
                return;
            // The first presence check sees an empty station; the seating check sees it again.
            rig.InputProbe.BeforeInputRead = null;
            rig.Io.SetInput(InputIo.PcbPlacementHeatSink1Present, true);
        };

        Assert.Equal(PcbPlacementState.WaitingForCarrier,
            rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1));
        Assert.True(rig.Work.Completed);
        Assert.Same(job, rig.Work.CurrentJob);
    }

    [Theory]
    [InlineData(OutputIo.PcbPlacementHandlerDown)]
    [InlineData(OutputIo.PcbPlacementIpmDown)]
    public async Task PlacementAllowsGripFeedbackOffAfterLoweringStarts(OutputIo releaseAt)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        var presses = 0;
        var lost = false;
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PcbPlacementIpmDown && on)
            {
                Assert.Equal(StationCylinderState.Down, rig.Placer.Lift);
                Assert.False(rig.Io.GetOutput(OutputIo.PcbPlacementVacuumEjector));
                Assert.False(rig.Io.GetInput(InputIo.PcbPlacementVacuumDetected));
                presses++;
            }
            if (output == releaseAt && on)
            {
                lost = true;
                Assert.Equal((rig.Position.X, rig.Position.Y, rig.Position.Z), rig.Motion.Position);
                Assert.False(rig.Motion.IsMoving);
                rig.Io.SetInputs(
                    (InputIo.PcbPlacementPcbDetected, false),
                    (InputIo.PcbPlacementVacuumDetected, false));
            }
        };
        await rig.ReceiveAsync();
        await rig.Placer.ExecuteStepAsync(PcbPlacementState.PreparingPlacement, HeatSinkSlot.HeatSink1, CancellationToken.None);
        Assert.Equal(PcbPlacementState.PlacingPcb, rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await rig.Placer.ExecuteStepAsync(
            PcbPlacementState.PlacingPcb, HeatSinkSlot.HeatSink1, timeout.Token);

        Assert.True(lost);
        Assert.Single(rig.Work.Assemblies);
        Assert.Equal(StationCylinderState.Down, rig.Placer.Lift);
        Assert.False(rig.Io.GetOutput(OutputIo.PcbPlacementIpmDown));
        Assert.Equal(PcbPlacementState.Retracting, rig.Placer.Phase);
        Assert.False(rig.Work.Completed);

        await rig.Placer.ExecuteStepAsync(PcbPlacementState.Retracting, null, timeout.Token);
        Assert.Equal(1, presses);
        Assert.True(rig.Work.Completed);
    }

    [Fact]
    public async Task PlacementStopsOnGripLossAtTargetBeforeLowering()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        await rig.Placer.ExecuteStepAsync(
            PcbPlacementState.PreparingPlacement, HeatSinkSlot.HeatSink1, CancellationToken.None);
        var lost = false;
        var lowered = false;
        rig.Motion.MovingChanged += moving =>
        {
            if (!moving && rig.Motion.Position == (rig.Position.X, rig.Position.Y, rig.Position.Z))
            {
                lost = true;
                rig.Io.SetInput(InputIo.PcbPlacementVacuumDetected, false);
            }
        };
        rig.Io.OutputChanged += (output, on) =>
            lowered |= output == OutputIo.PcbPlacementHandlerDown && on;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Placer.ExecuteStepAsync(
            PcbPlacementState.PlacingPcb, HeatSinkSlot.HeatSink1, timeout.Token));

        Assert.True(lost);
        Assert.False(lowered);
        Assert.True(rig.Io.GetOutput(OutputIo.PcbPlacementVacuumEjector));
        Assert.Empty(rig.Work.Assemblies);
    }

    [Theory]
    [InlineData(OutputIo.PcbPlacementVacuumEjector, false)]
    [InlineData(OutputIo.PcbPlacementVacuumEjector, true)]
    [InlineData(OutputIo.PcbPlacementIpmDown, false)]
    public async Task CarrierChangeStopsPlacementBeforeRecording(OutputIo changeOnRelease, bool replaceCarrier)
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        await rig.Placer.ExecuteStepAsync(rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, CancellationToken.None);
        var carrierChanged = false;
        var presses = 0;
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PcbPlacementIpmDown && on)
            {
                Assert.False(carrierChanged);
                presses++;
            }
            if (output != changeOnRelease || on)
                return;
            carrierChanged = true;
            if (replaceCarrier)
            {
                SetCarrier(rig.Io, InputIo.PcbPlacementHeatSink1Present, false);
                SetCarrier(rig.Io, InputIo.PcbPlacementHeatSink1Present, true);
            }
            else
                rig.Io.SetInput(InputIo.PcbPlacementBackupPlateUp, false);
        };

        Assert.Equal(PcbPlacementState.PlacingPcb, rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Placer.ExecuteStepAsync(rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, timeout.Token));
        Assert.Contains("carrier", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(carrierChanged);
        Assert.Equal(changeOnRelease == OutputIo.PcbPlacementIpmDown ? 1 : 0, presses);
        Assert.Empty(rig.Work.Assemblies);
    }

    [Fact]
    public async Task UnconfirmedPlacementCylinderDoesNotRecordAnAssembly()
    {
        using var rig = new PlacementRig();
        await rig.InitializeAsync();
        await rig.ReceiveAsync();
        await rig.Placer.ExecuteStepAsync(rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, CancellationToken.None);
        rig.Supply.Handoff = PcbSupplyHandoff.Unavailable;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var lowering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PcbPlacementHandlerDown && on)
            {
                rig.Io.AutoResponseEnabled = false;
                rig.Io.SetInput(InputIo.PcbPlacementHandlerUp, false);
                lowering.SetResult();
            }
        };

        var operation = rig.Placer.ExecuteStepAsync(
            rig.Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, stop.Token);
        try
        {
            await lowering.Task.WaitAsync(stop.Token);
            Assert.False(operation.IsCompleted);
            Assert.Equal(StationCylinderState.Between, rig.Placer.Lift);
            Assert.Empty(rig.Work.Assemblies);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            Assert.Empty(rig.Work.Assemblies);
        }
        finally
        {
            stop.Cancel();
            await ((Task)operation).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task VacuumTimeoutBeforeLiftKeepsPcbSupportedForMaintenance()
    {
        using var rig = new PlacementRig(vacuumTimeout: 300);
        await rig.InitializeAsync();
        rig.Placer.StepChanged += () =>
        {
            if (rig.Placer.Step is PcbPlacementState.ReceivingPcb)
                rig.Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
        };
        rig.Io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PcbPlacementVacuumEjector && on)
                rig.Io.SetInput(InputIo.PcbPlacementVacuumDetected, false);
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = rig.Placer.RunAsync(stop.Token);
        var failure = await Assert.ThrowsAsync<MaintenanceStopException>(() => run);
        Assert.IsType<IoTimeoutException>(failure.InnerException);
        Assert.Equal(rig.Settings.ReceiveZ, rig.Motion.Position.Z);
        Assert.Equal(PcbSupplyHandoff.Holding, rig.Supply.Handoff);
        Assert.False(rig.Work.Completed);
        Assert.Empty(rig.Work.Assemblies);
        Assert.False(rig.Motion.IsMoving);
    }

    private sealed class PlacementRig : IDisposable
    {
        public PlacementRig(bool probeFeedback = false, OperationCancellation? operations = null, bool acknowledgeDeparture = true, int vacuumTimeout = 10_000, bool probeInputs = false)
        {
            AcknowledgeDeparture = acknowledgeDeparture;
            Settings = new PcbPlacementHandlerSettings
            {
                Motion = new() { HorizontalSpeed = 200, ZSpeed = 50 },
                HandoffPosition = new() { X = 50, Y = 10, Z = 8 },
                ReceiveZ = 12,
            };
            Position = new() { X = 70, Y = 20, Z = 10 };
            Io = new(Outputs(new PcbPlacementHandlerHardwareSettings(), new PcbPlacementStationHardwareSettings()), new() { TimeoutMilliseconds = vacuumTimeout });
            Motion = new(Settings.Motion, operations ?? new());

            Supply = new() { Handoff = PcbSupplyHandoff.Holding };
            Units = new();
            IIoService io = Io;
            if (probeInputs)
            {
                io = System.Reflection.DispatchProxy.Create<IIoService, IoTests.OutputReadProbe>();
                InputProbe = (IoTests.OutputReadProbe)io;
                InputProbe.Io = Io;
            }
            Work = BackupPlateStation.CreatePcbPlacement(io);
            var recipes = new RecipeManager(OpenMachineStore(), new());
            recipes.Current.PcbPlacement.HeatSink1PcbPlacementPosition = Position;
            IMotionFeedback feedback = Motion;
            if (probeFeedback)
            {
                feedback = System.Reflection.DispatchProxy.Create<IXyMotion, MachineTestSupport.ScopedMotionProbe>();
                FeedbackProbe = (MachineTestSupport.ScopedMotionProbe)feedback;
                FeedbackProbe.Motion = Motion;
                FeedbackProbe.ReportReady = true;
            }
            Placer = new PcbPlacer((IXyMotion)feedback, new MotionStatus(feedback),
                io,
                Settings,
                Supply,
                Work,
                recipes,
                Units);
            Io.OutputChanged += OnOutputChanged;
            Placer.Changed += OnPlacementChanged;
        }

        private bool AcknowledgeDeparture { get; }
        public AxisPosition Position { get; }
        public UnitSettings Units { get; }
        public PcbPlacementHandlerSettings Settings { get; }
        public VirtualIoService Io { get; }
        public VirtualMotionService Motion { get; }
        public BackupPlateStation Work { get; }
        public PcbPlacer Placer { get; }
        public IoTests.OutputReadProbe? InputProbe { get; }
        public MachineTestSupport.ScopedMotionProbe? FeedbackProbe { get; }
        public SupplyFeedback Supply { get; }

        public async Task ReceiveAsync()
        {
            Supply.Handoff = PcbSupplyHandoff.Holding;
            Io.SetInput(InputIo.PcbPlacementPcbDetected, true);
            await Placer.ExecuteStepAsync(Placer.GetNextStep(HeatSinkSlot.HeatSink1), HeatSinkSlot.HeatSink1, CancellationToken.None);
            Supply.Handoff = PcbSupplyHandoff.Released;
        }

        public async Task InitializeAsync()
        {
            Io.Initialize();
            Motion.Initialize();
            await HomeAsync(Motion, 2_000);
            Io.SetInput(InputIo.PcbPlacementHeatSink1Present, true);
            await Work.SeatAsync(CancellationToken.None);
            await Placer.SetLiftDownAsync(false);
            Io.SetOutput(OutputIo.PcbPlacementIpmDown, true);
            await Placer.MoveAxisAsync(MotionAxis.Z, Settings.HandoffPosition.Z);
        }

        private void OnOutputChanged(OutputIo output, bool on)
        {
            if (output == OutputIo.PcbPlacementVacuumEjector)
                Io.SetInput(InputIo.PcbPlacementVacuumDetected, on);
        }

        private void OnPlacementChanged()
        {
            if (AcknowledgeDeparture && Supply.Handoff == PcbSupplyHandoff.Released
                && Placer.Handoff == PcbPlacementHandoff.Clear)
                Supply.Handoff = PcbSupplyHandoff.Unavailable;
        }

        public void Dispose()
        {
            Motion.Dispose();
        }
    }

    private sealed class SupplyFeedback : IPcbSupplyHandoff
    {
        public event Action? Changed;
        public bool PcbSecured => Handoff == PcbSupplyHandoff.Holding;
        public PcbSupplyHandoff Handoff
        {
            get;
            set
            {
                field = value;
                Changed?.Invoke();
            }
        }
    }
}
