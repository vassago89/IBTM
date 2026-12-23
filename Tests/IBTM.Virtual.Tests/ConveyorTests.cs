using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IBTM.BackupPlate;
using IBTM.Conveyor;
using IBTM.Core;
using IBTM.Device;
using IBTM.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IBTM.Virtual.Tests.VirtualTestSupport;

namespace IBTM.Virtual.Tests;

public sealed class ConveyorTests
{
    [Fact]
    public async Task FrontWaitKeepsJobUntilEntryStartsReceipt()
    {
        var io = CreateIo();
        io.Initialize();
        var placement = BackupPlateStation.CreatePcbPlacement(io);
        var units = new UnitSettings();
        var conveyor = new MainConveyor(io, new(), new(), placement,
            VirtualTestSupport.CreateFasteningBackup(io, seated: false), CreateInspectionStation(io, units), units);
        var job = placement.CurrentJob;
        var assembly = placement.GetAssembly(HeatSinkSlot.HeatSink1);
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, true);
            Assert.Same(job, placement.CurrentJob);
            Assert.Same(assembly, Assert.Single(placement.Assemblies));
            io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            Assert.NotSame(job, placement.CurrentJob);
            Assert.Empty(placement.Assemblies);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingCarrierDuringPlateRaiseStopsWithoutLoweringOrReplacingWork(bool fastening)
    {
        var io = CreateIo();
        io.Initialize();
        var placement = BackupPlateStation.CreatePcbPlacement(io);
        var boltStation = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var units = new UnitSettings();
        var conveyor = new MainConveyor(io, new(), new(), placement, boltStation,
            CreateInspectionStation(io, units), units);
        var station = fastening ? boltStation : placement;
        var input = fastening ? InputIo.BoltFasteningHeatSink1Present : InputIo.PcbPlacementHeatSink1Present;
        var plate = fastening ? OutputIo.BoltFasteningBackupPlateUp : OutputIo.PcbPlacementBackupPlateUp;
        var stopper = fastening ? OutputIo.BoltFasteningStopperUp : OutputIo.PcbPlacementStopperUp;
        SetCarrier(io, input, true);
        await station.SetStopperUpAsync(true, default);
        var job = station.CurrentJob;
        var assembly = station.GetAssembly(HeatSinkSlot.HeatSink1);
        var raises = 0;
        var lowers = 0;
        if (fastening)
        {
            boltStation.Motion!.Feedback.MovingChanged += moving =>
            {
                if (!moving)
                    return;
                if (boltStation.Motion.Feedback.Position.Z == 0)
                {
                    raises++;
                    SetCarrier(io, input, false);
                }
                else
                {
                    lowers++;
                    SetCarrier(io, input, true);
                }
            };
        }
        io.OutputChanged += (output, on) =>
        {
            if (output != plate)
                return;
            if (on)
            {
                raises++;
                SetCarrier(io, input, false);
            }
            else if (raises > 0)
            {
                lowers++;
                SetCarrier(io, input, true);
            }
        };
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await Assert.ThrowsAsync<MotionInterlockException>(() => run.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(1, raises);
            Assert.Equal(0, lowers);
            Assert.Equal(StationCylinderState.Up, station.BackupPlate);
            Assert.True(io.GetOutput(stopper));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.Same(job, station.CurrentJob);
            Assert.Same(assembly, Assert.Single(station.Assemblies));
        }
        finally
        {
            stop.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (MotionInterlockException) { }
        }
    }

    [Fact]
    public async Task MaintenanceWithdrawsFrontReadyWithoutStartingAnEmptyBelt()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io, inspectionEnabled: false);
        io.Initialize();
        io.SetInput(InputIo.AutoMode, false);
        io.SetInput(InputIo.MainConveyorAvailableFromFront2, false);
        io.SetInput(InputIo.MainConveyorReadyFromRear, false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var run = conveyor.RunAsync(stop.Token);
        await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, true);
        conveyor.IsTransferPaused = true;
        await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, false);
        io.SetInput(InputIo.MainConveyorAvailableFromFront2, true);
        Assert.True(await WaitUntilAsync(() => conveyor.Step is MainConveyorState.WaitingForFrontCarrier,
            TimeSpan.FromSeconds(1)));
        Assert.True(conveyor.IsRunning);
        stop.Cancel();
        await run;
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
        Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
        Assert.False(conveyor.IsRunning);
    }

    [Fact]
    public async Task MaintenanceFinishesIncomingTransferAndSeatsTheCarrier()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io, inspectionEnabled: false);
        io.Initialize();
        io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            conveyor.IsTransferPaused = true;
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            io.SetInputs((InputIo.MainConveyorEntryCarrierDetected, false),
                (InputIo.PcbPlacementHeatSink1Present, true), (InputIo.PcbPlacementHeatSink2Present, true));
            Assert.True(await WaitUntilAsync(() => conveyor.Step is MainConveyorState.WaitingForPcbPlacement,
                TimeSpan.FromSeconds(2)));
            Assert.True(io.GetInput(InputIo.PcbPlacementBackupPlateUp));
            Assert.False(io.GetInput(InputIo.PcbPlacementBackupPlateDown));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
        }
        finally
        {
            stop.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task MaintenanceKeepsCompletedInspectionCarrierAndPreparesUnfinishedInspection()
    {
        var io = CreateIo();
        var units = new UnitSettings();
        var inspection = CreateInspectionStation(io, units);
        var conveyor = new MainConveyor(io, new(), new(), BackupPlateStation.CreatePcbPlacement(io),
            VirtualTestSupport.CreateFasteningBackup(io, seated: false), inspection, units);
        io.Initialize();
        var motion = (IXyMotion)inspection.Motion.Feedback;
        await motion.HomeAsync(MotionAxis.X, 20_000);
        await motion.HomeAsync(MotionAxis.Y, 20_000);
        io.SetInput(InputIo.InspectionHeatSink1Present, true);
        io.SetInput(InputIo.MainConveyorReadyFromRear, true);
        conveyor.IsTransferPaused = true;
        Assert.Equal(MainConveyorState.PreparingInspectionCarrier, conveyor.GetNextStep(false));
        inspection.Station.Complete();
        Assert.Equal(MainConveyorState.WaitingForFrontCarrier, conveyor.GetNextStep(false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SmemaTestSignalWakesConveyorWithoutChangingPhysicalInput(bool receive)
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io, inspectionEnabled: false);
        io.Initialize();
        io.SetInput(InputIo.AutoMode, true);
        io.SetInput(InputIo.MainConveyorAvailableFromFront2, false);
        io.SetInput(InputIo.MainConveyorReadyFromRear, false);
        if (!receive)
            await SetSeatedCarrierAsync(io, io, InputIo.InspectionHeatSink1Present, OutputIo.InspectionBackupPlateUp);
        Assert.False(conveyor.TestUpstreamCarrierAvailable);
        Assert.False(conveyor.TestDownstreamReady);
        var input = receive ? InputIo.MainConveyorAvailableFromFront2 : InputIo.MainConveyorReadyFromRear;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conveyor.Trace += message =>
        {
            if (message.StartsWith("Waiting for feedback / work change:", StringComparison.Ordinal))
                waiting.TrySetResult();
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            if (receive)
                conveyor.TestUpstreamCarrierAvailable = true;
            else
                conveyor.TestDownstreamReady = true;
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
            Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
            Assert.False(io.GetInput(input));
            Assert.Equal(receive, conveyor.TestUpstreamCarrierAvailable);
            Assert.Equal(!receive, conveyor.TestDownstreamReady);
            Assert.False(io.GetInput(InputIo.MainConveyorEntryCarrierDetected));
            Assert.False(io.GetInput(InputIo.PcbPlacementHeatSink1Present));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.Equal(receive, conveyor.TestUpstreamCarrierAvailable);
        Assert.Equal(!receive, conveyor.TestDownstreamReady);

        io.SetInput(input, true);
        conveyor.TestUpstreamCarrierAvailable = false;
        conveyor.TestDownstreamReady = false;
        Assert.False(conveyor.UpstreamCarrierAvailable);
        Assert.False(conveyor.DownstreamReady);
        io.SetInput(InputIo.AutoMode, false);
        Assert.True(receive ? conveyor.UpstreamCarrierAvailable : conveyor.DownstreamReady);
        io.SetInput(input, false);
        Assert.False(conveyor.UpstreamCarrierAvailable);
        Assert.False(conveyor.DownstreamReady);
    }

    [Fact]
    public async Task StartupPreparationPreservesOccupiedSupportsWithoutTreatingNgDetectionAsGrip()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io);
        io.Initialize();
        await SetSeatedCarrierAsync(io, io, InputIo.PcbPlacementHeatSink1Present, OutputIo.PcbPlacementBackupPlateUp);
        await SetSeatedCarrierAsync(io, io, InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        await SetSeatedCarrierAsync(io, io, InputIo.InspectionHeatSink1Present, OutputIo.InspectionBackupPlateUp);
        var lowered = new List<OutputIo>();
        io.OutputChanged += (output, on) =>
        {
            if (!on && output is OutputIo.PcbPlacementBackupPlateUp
                or OutputIo.BoltFasteningBackupPlateUp or OutputIo.InspectionBackupPlateUp)
                lowered.Add(output);
        };

        await conveyor.PrepareEmptyStationsAsync(default);
        Assert.Empty(lowered);
        io.SetInput(InputIo.NgCarrierDetected, true);
        VirtualTestSupport.SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
        await conveyor.PrepareEmptyStationsAsync(default);
        Assert.Equal(OutputIo.InspectionBackupPlateUp, Assert.Single(lowered));
        Assert.True(io.GetOutput(OutputIo.PcbPlacementBackupPlateUp));
        Assert.Equal(StationCylinderState.Up, CreateFasteningBackup(io, seated: false).BackupPlate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedSeatingRestartsFromCurrentPresenceWithoutReset(bool fromFront)
    {
        var io = CreateIo();
        io.Initialize();
        var conveyor = CreateConveyor(io, placementEnabled: fromFront,
            settings: new ConveyorSettings { CarrierStopDelaySeconds = 30 });
        var destination = fromFront ? InputIo.PcbPlacementHeatSink2Present : InputIo.BoltFasteningHeatSink2Present;
        var other = fromFront ? InputIo.PcbPlacementHeatSink1Present : InputIo.BoltFasteningHeatSink1Present;
        var station = fromFront ? BackupPlateStation.CreatePcbPlacement(io) : CreateFasteningBackup(io, seated: false);
        var pushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conveyor.Trace += message =>
        {
            if (message.Contains("target=seating push", StringComparison.Ordinal))
                pushing.TrySetResult();
        };
        if (fromFront)
            io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
        else
            await SetSeatedCarrierAsync(io, io, InputIo.PcbPlacementHeatSink1Present, OutputIo.PcbPlacementBackupPlateUp);

        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            io.SetInput(InputIo.MainConveyorEntryCarrierDetected, false);
            VirtualTestSupport.SetCarrier(io, InputIo.PcbPlacementHeatSink1Present, false);
            io.SetInput(destination, true);
            await pushing.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }

        Assert.Equal(StationCylinderState.Down, station.BackupPlate);
        io.SetInputs((other, true), (destination, false));
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.True(io.GetInput(other));
        using var idleStop = new CancellationTokenSource();
        var idle = conveyor.RunAsync(idleStop.Token);
        try
        {
            await WaitUntilAsync(() => station.BackupPlate == StationCylinderState.Up);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        }
        finally
        {
            idleStop.Cancel();
            await idle.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task InterruptedPlateRaiseUsesFeedbackOnRestartWithoutLoweringSupport()
    {
        var io = CreateIo();
        io.Initialize();
        var conveyor = CreateConveyor(io, placementEnabled: false);
        await SetSeatedCarrierAsync(io, io, InputIo.PcbPlacementHeatSink1Present, OutputIo.PcbPlacementBackupPlateUp);
        var backup = CreateFasteningBackup(io, seated: false);
        backup.Motion!.Feedback.PositionChanged += StopDuringRaise;
        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            VirtualTestSupport.SetCarrier(io, InputIo.PcbPlacementHeatSink1Present, false);
            io.SetInputs(
                (InputIo.BoltFasteningHeatSink1Present, true),
                (InputIo.BoltFasteningHeatSink2Present, true));
            await run.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(StationCylinderState.Between, backup.BackupPlate);
        }
        finally
        {
            backup.Motion.Feedback.PositionChanged -= StopDuringRaise;
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }

        var repeatedPush = false;
        var loweredSupport = false;
        io.OutputChanged += (output, on) =>
        {
            repeatedPush |= output == OutputIo.MainConveyorRun && on;
        };
        var stoppedZ = backup.Motion.Feedback.Position.Z;
        backup.Motion.Feedback.PositionChanged += (x, y, z) => loweredSupport |= z < stoppedZ;
        using var restartStop = new CancellationTokenSource();
        var restarted = conveyor.RunAsync(restartStop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.BoltFasteningStopperUp, false);
        }
        finally
        {
            restartStop.Cancel();
            await restarted.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.False(repeatedPush);
        Assert.False(loweredSupport);

        void StopDuringRaise(double x, double y, double z)
        {
            if (z <= 0.1)
                return;
            conveyor.Stop();
        }
    }

    [Fact]
    public async Task MissingCarrierAfterSeatingStopsTransferAndRestartPreservesRaisedSupport()
    {
        var io = CreateIo();
        io.Initialize();
        var conveyor = CreateConveyor(io,
            settings: new ConveyorSettings { CarrierStopDelaySeconds = 0.2 });
        var pushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conveyor.Trace += message =>
        {
            if (message.Contains("target=seating push", StringComparison.Ordinal))
                pushing.TrySetResult();
        };
        io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            io.SetInput(InputIo.MainConveyorEntryCarrierDetected, false);
            io.SetInputs(
                (InputIo.PcbPlacementHeatSink1Present, true),
                (InputIo.PcbPlacementHeatSink2Present, true));
            await pushing.Task.WaitAsync(TimeSpan.FromSeconds(2));
            VirtualTestSupport.SetCarrier(io, InputIo.PcbPlacementHeatSink1Present, false);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => run.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Contains("not detected after the seating push", failure.Message);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(io.GetOutput(OutputIo.PcbPlacementBackupPlateUp));
            Assert.Equal(MainConveyorState.WaitingForFrontCarrier, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));
        }
        finally
        {
            conveyor.Stop();
        }

        await SetSeatedCarrierAsync(io, io, InputIo.PcbPlacementHeatSink1Present, OutputIo.PcbPlacementBackupPlateUp);
        var unsafeOutput = false;
        io.OutputChanged += (output, on) =>
        {
            unsafeOutput |= (output == OutputIo.MainConveyorRun && on) || (output == OutputIo.PcbPlacementBackupPlateUp && !on);
        };
        using var restartStop = new CancellationTokenSource();
        var restarted = conveyor.RunAsync(restartStop.Token);
        Assert.Equal(MainConveyorState.WaitingForPcbPlacement, conveyor.Step);
        restartStop.Cancel();
        await restarted.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(unsafeOutput);
        Assert.True(io.GetInput(InputIo.PcbPlacementBackupPlateUp));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransferStopsWhenDestinationSupportFeedbackIsLost(bool duringSeatingPush)
    {
        var io = CreateIo();
        io.Initialize();
        var conveyor = CreateConveyor(io,
            settings: new ConveyorSettings { CarrierStopDelaySeconds = 30 });
        var pushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conveyor.Trace += message =>
        {
            if (message.Contains("target=seating push", StringComparison.Ordinal))
                pushing.TrySetResult();
        };
        io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            if (duringSeatingPush)
            {
                io.SetInput(InputIo.PcbPlacementHeatSink2Present, true);
                await pushing.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
            io.SetInput(duringSeatingPush
                ? InputIo.PcbPlacementBackupPlateDown : InputIo.PcbPlacementStopperUp, false);

            var error = await Assert.ThrowsAsync<MotionInterlockException>(
                () => run.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Contains("backup plate DOWN and stopper UP", error.Message);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
            Assert.False(io.GetOutput(OutputIo.PcbPlacementBackupPlateUp));
        }
        finally
        {
            stop.Cancel();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing
                | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopCancelsCarrierArrivalOrSeatingDelayWithoutRaisingThePlate(bool arrived)
    {
        var io = CreateIo();
        io.Initialize();
        var conveyor = CreateConveyor(
            io,
            settings: new ConveyorSettings { CarrierStopDelaySeconds = 30 });
        io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = conveyor.RunAsync(cancellation.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            io.SetInputs(
                (InputIo.PcbPlacementHeatSink1Present, arrived),
                (InputIo.PcbPlacementHeatSink2Present, arrived));
            await Task.Delay(50);
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));

            conveyor.Stop();

            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            await run.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(io.GetOutput(OutputIo.PcbPlacementBackupPlateUp));
        }
        finally
        {
            cancellation.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task AutomaticConveyorClearsOutputsBeforeReportingStoppedOnFailure()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io);
        io.Initialize();
        var failure = new IOException("Automatic conveyor startup failed.");
        var ended = false;
        var outputsOnAtEnd = false;
        conveyor.Trace += message =>
        {
            if (message != "MainConveyor: run started.")
                return;
            io.SetOutput(OutputIo.MainConveyorRun, true);
            io.SetOutput(OutputIo.MainConveyorNormalSpeed, true);
            io.SetOutput(OutputIo.MainConveyorReadyToFront2, true);
            io.SetOutput(OutputIo.MainConveyorAvailableToRear, true);
            throw failure;
        };
        conveyor.StepChanged += () =>
        {
            if (conveyor.IsRunning)
                return;
            ended = true;
            outputsOnAtEnd = io.GetOutput(OutputIo.MainConveyorRun)
                || io.GetOutput(OutputIo.MainConveyorNormalSpeed)
                || io.GetOutput(OutputIo.MainConveyorReadyToFront2)
                || io.GetOutput(OutputIo.MainConveyorAvailableToRear);
        };

        Assert.Same(failure, await Record.ExceptionAsync(() => conveyor.RunAsync()));

        Assert.True(ended);
        Assert.False(outputsOnAtEnd);
        Assert.False(conveyor.IsRunning);
        Assert.Null(conveyor.Step);
    }

    [Fact]
    public async Task ConveyorStopsMotorAndPreservesRunFailureWhenHandshakeCleanupFails()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io);
        io.Initialize();
        var running = false;
        var runError = new IOException("Conveyor transfer failed.");
        var cleanupError = new IOException("Handshake OFF failed.");
        void FailHandshakeOff(OutputIo output, bool value)
        {
            if (output == OutputIo.MainConveyorRun && value)
            {
                io.SetOutput(OutputIo.MainConveyorReadyToFront2, true);
                io.SetOutput(OutputIo.MainConveyorAvailableToRear, true);
                running = true;
                throw runError;
            }
            if (running && output == OutputIo.MainConveyorReadyToFront2 && !value)
                throw cleanupError;
        }

        io.OutputChanged += FailHandshakeOff;
        try
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => conveyor.RunMotorAsync());
            Assert.Equal(new[] { runError, cleanupError }, failure.InnerExceptions);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
        }
        finally
        {
            io.OutputChanged -= FailHandshakeOff;
            conveyor.Stop();
        }

        using var cancellation = new CancellationTokenSource();
        var restarted = conveyor.RunMotorAsync(cancellation.Token);
        Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restarted);
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopDuringMotorSetupCannotTurnRunBackOn(bool manual)
    {
        var io = CreateIo();
        _ = new VirtualMachine(io, [], CreateFasteningBackup(io, seated: false).Motion!.Feedback, 0);
        var conveyor = CreateConveyor(io);
        io.Initialize();
        io.SetInput(InputIo.MainConveyorAvailableFromFront2, true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var stoppedDuringSetup = false;
        var started = false;
        io.OutputChanged += (output, value) =>
        {
            started |= output == OutputIo.MainConveyorRun && value;
            if (output == OutputIo.MainConveyorForward && value)
            {
                stoppedDuringSetup = true;
                stop.Cancel();
            }
        };

        if (manual)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => conveyor.RunMotorAsync(stop.Token));
        }
        else
        {
            await conveyor.RunAsync(stop.Token);
        }

        Assert.True(stoppedDuringSetup);
        Assert.False(started);
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.False(io.GetOutput(OutputIo.MainConveyorNormalSpeed));
    }

    [Fact]
    public async Task MainConveyorDoesNotInferCarrierFromCylinderPositions()
    {
        var virtualIo = CreateIo();
        IIoService io = virtualIo;
        _ = new VirtualMachine(virtualIo, [], CreateFasteningBackup(virtualIo, seated: false).Motion!.Feedback, 0);
        var conveyor = CreateConveyor(io);

        io.Initialize();
        virtualIo.SetInput(InputIo.MainConveyorAvailableFromFront2, false);
        await Task.WhenAll(
            io.SetOutputAndWaitAsync(OutputIo.PcbPlacementBackupPlateUp, false),
            io.SetOutputAndWaitAsync(OutputIo.PcbPlacementStopperUp, false),
            CreateFasteningBackup(io, seated: false).SetBackupPlateUpAsync(false, default),
            io.SetOutputAndWaitAsync(OutputIo.BoltFasteningStopperUp, true));

        Assert.Equal(MainConveyorState.WaitingForFrontCarrier, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
    }

    [Fact]
    public async Task InterruptedInitialSeatingRestartsWithoutManualClear()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io);
        io.Initialize();
        io.AutoResponseEnabled = false;
        io.SetInput(InputIo.PcbPlacementHeatSink1Present, true);
        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.PcbPlacementStopperUp, true);
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }

        io.SetInputs(
            (InputIo.PcbPlacementStopperDown, false),
            (InputIo.PcbPlacementStopperUp, true));
        io.AutoResponseEnabled = true;
        using var restartStop = new CancellationTokenSource();
        var restarted = conveyor.RunAsync(restartStop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.PcbPlacementBackupPlateUp, true);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        }
        finally
        {
            restartStop.Cancel();
            await restarted.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    private static MainConveyor CreateConveyor(
        IIoService io,
        bool placementEnabled = true,
        bool boltFasteningEnabled = true,
        bool inspectionEnabled = true,
        ConveyorSettings? settings = null)
    {
        var units = new UnitSettings
        {
            PcbPlacement = placementEnabled,
            BoltFastening = boltFasteningEnabled,
            Inspection = inspectionEnabled,
        };
        var placement = BackupPlateStation.CreatePcbPlacement(io);
        var fastening = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var inspection = CreateInspectionStation(io, units);
        // Conveyor-only tests supply the completion normally reported by each station loop.
        foreach (var (station, enabled) in new[] { (placement, units.PcbPlacement), (fastening, units.BoltFastening), (inspection.Station, units.Inspection) })
        {
            void CompleteDisabledWork()
            {
                if (!enabled
                    && (station.CarrierSeated
                        || ReferenceEquals(station, inspection.Station) && inspection.IsAtInspectionPosition))
                    station.Complete(station.CurrentJob);
            }

            station.Changed += CompleteDisabledWork;
            CompleteDisabledWork();
        }
        return new(
            io,
            settings ?? new ConveyorSettings { CarrierStopDelaySeconds = 0 },
            new OperationCancellation(),
            placement,
            fastening,
            inspection,
            units);
    }

    private static InspectionStation CreateInspectionStation(IIoService io, UnitSettings? units = null)
    {
        var settings = new InspectionGantrySettings();
        var operations = new OperationCancellation();
        var motion = new VirtualMotionService(settings.Motion, operations, hasZ: false);
        motion.Initialize();
        return CreateNgTransfer(io, motion, operations, settings,
            new NgCarrierTransferSettings { CarrierPickupPosition = new(), WaitingPosition = new() },
            units ?? new UnitSettings { MainConveyor = false });
    }

    private static VirtualIoService CreateIo(int timeoutMilliseconds = 3_000)
    {
        var io = new VirtualIoService(
            Outputs(new ConveyorHardwareSettings(), new NgCarrierTransferHardwareSettings(),
                new PcbPlacementStationHardwareSettings(), new BoltFasteningStationHardwareSettings(),
                new InspectionStationHardwareSettings()),
            new MachineOptions { TimeoutMilliseconds = timeoutMilliseconds });
        io.SetInput(InputIo.AutoMode, false);
        return io;
    }

    private static async Task SetSeatedCarrierAsync(
        VirtualIoService virtualIo,
        IIoService io,
        InputIo carrier,
        OutputIo backupPlate)
    {
        virtualIo.SetInput(carrier, true);
        if (backupPlate == OutputIo.BoltFasteningBackupPlateUp)
            await VirtualTestSupport.CreateFasteningBackup(io, seated: false).SetBackupPlateUpAsync(true, CancellationToken.None);
        else
            await io.SetOutputAndWaitAsync(backupPlate, true);
        var stopper = backupPlate switch
        {
            OutputIo.PcbPlacementBackupPlateUp => OutputIo.PcbPlacementStopperUp,
            OutputIo.BoltFasteningBackupPlateUp => OutputIo.BoltFasteningStopperUp,
            _ => OutputIo.InspectionStopperUp,
        };
        await io.SetOutputAndWaitAsync(stopper, false);
    }

    private static async Task WaitForSupportAsync(IIoService io, OutputIo plate, bool raised)
    {
        if (plate != OutputIo.BoltFasteningBackupPlateUp)
        {
            await WaitForOutputAsync(io, plate, raised);
            return;
        }
        var station = CreateFasteningBackup(io, seated: false);
        Assert.True(await WaitUntilAsync(() => station.BackupPlate
            == (raised ? StationCylinderState.Up : StationCylinderState.Down), TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void HeatSinkInputChangesDoNotEraseCompletionOrTransferredNg()
    {
        var io = CreateIo();
        var source = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var destination = CreateInspectionStation(io);
        io.Initialize();
        VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        var assembly = source.GetAssembly(HeatSinkSlot.HeatSink1);
        var result = assembly.RecordBolt(FasteningHead.Shooting, VirtualTestSupport.BoltId(1), new(false, 1.25));
        source.Complete(source.CurrentJob);
        var changes = 0;
        source.Changed += () => changes++;

        io.SetInputs((InputIo.BoltFasteningHeatSink1Present, false), (InputIo.BoltFasteningHeatSink2Present, true));

        Assert.Equal(2, changes);
        Assert.True(source.Completed);
        Assert.Equal(AssemblyResult.Ng, Assert.Single(source.Assemblies).Result);
        Assert.Same(result, assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)]);

        VirtualTestSupport.SetCarrier(io, InputIo.InspectionHeatSink1Present, true);
        io.SetInput(InputIo.InspectionHeatSink1Present, false);
        io.SetInput(InputIo.InspectionHeatSink2Present, true);
        source.TransferAssembliesTo(destination.Station, source.CurrentJob, destination.Station.CurrentJob);

        Assert.Empty(source.Assemblies);
        Assert.Same(assembly, Assert.Single(destination.Station.Assemblies));
        Assert.False(destination.Station.Completed);
        Assert.True(destination.HasNg);
        assembly.CompleteInspection();
        destination.Station.Complete(destination.Station.CurrentJob);
        io.SetInputs((InputIo.InspectionHeatSink1Present, true), (InputIo.InspectionHeatSink2Present, false));
        Assert.True(destination.Station.Completed);
        Assert.True(destination.HasNg);

        VirtualTestSupport.SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
        VirtualTestSupport.SetCarrier(io, InputIo.InspectionHeatSink1Present, true);
        Assert.Same(assembly, Assert.Single(destination.Station.Assemblies));
        Assert.True(destination.Station.Completed);
        Assert.True(destination.HasNg);
    }

    [Fact]
    public void DestinationSensorDoesNotMoveWorkWithoutTransfer()
    {
        var virtualIo = CreateIo();
        IIoService io = virtualIo;
        var placementWork = BackupPlateStation.CreatePcbPlacement(io);
        var boltWork = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        _ = new MainConveyor(
            io,
            new ConveyorSettings { CarrierStopDelaySeconds = 0 },
            new OperationCancellation(),
            placementWork,
            boltWork,
            CreateInspectionStation(io),
            new UnitSettings { Inspection = false });

        io.Initialize();
        var assembly = placementWork.GetAssembly(HeatSinkSlot.HeatSink1);
        VirtualTestSupport.SetCarrier(virtualIo, InputIo.BoltFasteningHeatSink1Present, true);

        Assert.Same(assembly, Assert.Single(placementWork.Assemblies));
        Assert.Empty(boltWork.Assemblies);
    }

    [Fact]
    public void DisabledInspectionCanTransferCarrierAlreadyPresentAtStartup()
    {
        var io = CreateIo();
        io.Initialize();
        VirtualTestSupport.SetCarrier(io, InputIo.InspectionHeatSink1Present, true);
        io.SetInput(InputIo.InspectionBackupPlateDown, false);
        io.SetInput(InputIo.InspectionBackupPlateUp, true);
        io.SetInput(InputIo.InspectionStopperUp, false);
        io.SetInput(InputIo.InspectionStopperDown, true);

        var work = CreateInspectionStation(io,
            new UnitSettings { Inspection = false });

        Assert.True(work.Station.CarrierSeated);
        Assert.False(work.IsTransferAllowed);
        work.Station.Complete(work.Station.CurrentJob);
        Assert.True(work.IsTransferAllowed);
        Assert.True(work.RouteToNg);
        Assert.False(work.HasNg);
        work.Station.GetAssembly(HeatSinkSlot.HeatSink1).RecordBolt(FasteningHead.Shooting, VirtualTestSupport.BoltId(1), new BoltResult(false, 1.25));
        Assert.True(work.HasNg);

        VirtualTestSupport.SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
        Assert.False(work.IsTransferAllowed);
        Assert.False(work.HasNg);
    }

    [Theory]
    [InlineData(InputIo.MainConveyorEntryCarrierDetected)]
    [InlineData(InputIo.MainConveyorAvailableFromFront2)]
    public async Task EitherEntrySensorOrFrontSmemaStartsReceiving(InputIo trigger)
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io);
        io.Initialize();
        Assert.Equal(MainConveyorState.WaitingForFrontCarrier, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conveyor.Trace += message =>
        {
            if (message.StartsWith("Waiting for feedback / work change:", StringComparison.Ordinal))
                waiting.TrySetResult();
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            io.SetInput(trigger, true);
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);

            Assert.Equal(MainConveyorState.ReceivingFrontCarrier, conveyor.Step);
            Assert.Equal(trigger == InputIo.MainConveyorEntryCarrierDetected, io.GetInput(InputIo.MainConveyorEntryCarrierDetected));
            Assert.Equal(trigger == InputIo.MainConveyorAvailableFromFront2, conveyor.UpstreamCarrierAvailable);
            Assert.True(io.GetInput(InputIo.PcbPlacementBackupPlateDown));
            Assert.True(io.GetInput(InputIo.PcbPlacementStopperUp));

            // HS2 completes receipt even when SMEMA started the belt without an entry edge.
            io.SetInputs((InputIo.PcbPlacementHeatSink1Present, true),
                (InputIo.PcbPlacementHeatSink2Present, true));
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, false);
            await ((IIoService)io).WaitForInputAsync(InputIo.PcbPlacementBackupPlateUp, true);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
    }

    [Fact]
    public async Task EntryDuringFasteningStartsBeltWhenWakePrecedesEntryRecording()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io);
        io.Initialize();
        await SetSeatedCarrierAsync(io, io,
            InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        Assert.Equal(MainConveyorState.WaitingForBoltFastening, conveyor.GetNextStep(false));

        var waitingForEntry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wokeBeforeEntryRecording = new ManualResetEventSlim();
        conveyor.Trace += message =>
        {
            if (!message.StartsWith("Waiting for feedback / work change:", StringComparison.Ordinal)
                || !message.Contains("Entry carrier detected=ON", StringComparison.Ordinal))
                return;
            waitingForEntry.TrySetResult();
            if (message.Contains(nameof(MainConveyorState.ReceivingFrontCarrier), StringComparison.Ordinal))
                wokeBeforeEntryRecording.Set();
        };
        // AutoUnit subscribed first; the receipt subscribes after RunAsync starts.
        // Let the first wake finish before that receipt records the same input edge.
        io.InputChanged += (input, on) =>
        {
            if (input == InputIo.MainConveyorEntryCarrierDetected && on)
                Assert.True(wokeBeforeEntryRecording.Wait(TimeSpan.FromSeconds(2)));
        };

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await waitingForEntry.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            await Task.Run(() => io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true));
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);

            Assert.Equal(MainConveyorState.ReceivingFrontCarrier, conveyor.Step);
            Assert.True((CreateFasteningBackup(io, seated: false).BackupPlate == StationCylinderState.Up));
            Assert.True(io.GetInput(InputIo.BoltFasteningStopperDown));
            Assert.True(io.GetInput(InputIo.PcbPlacementBackupPlateDown));
            Assert.True(io.GetInput(InputIo.PcbPlacementStopperUp));
            Assert.False(conveyor.UpstreamCarrierAvailable);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
    }

    [Theory]
    [InlineData(InputIo.PcbPlacementHeatSink2Present, true)]
    [InlineData(InputIo.PcbPlacementHeatSink2Present, false)]
    [InlineData(InputIo.BoltFasteningHeatSink2Present, false)]
    [InlineData(InputIo.InspectionHeatSink2Present, false)]
    public async Task TransferTimeoutStopsBeltAndReportsMissingArrivalInput(InputIo missingInput, bool smema)
    {
        var io = CreateIo(timeoutMilliseconds: 1_000);
        io.Initialize();
        var conveyor = CreateConveyor(
            io,
            placementEnabled: false,
            boltFasteningEnabled: false,
            settings: new ConveyorSettings { TransferTimeoutSeconds = 0.2 });
        switch (missingInput)
        {
            case InputIo.PcbPlacementHeatSink2Present:
                io.SetInput(smema ? InputIo.MainConveyorAvailableFromFront2 : InputIo.MainConveyorEntryCarrierDetected, true);
                break;
            case InputIo.BoltFasteningHeatSink2Present:
                await SetSeatedCarrierAsync(io, io,
                    InputIo.PcbPlacementHeatSink1Present, OutputIo.PcbPlacementBackupPlateUp);
                break;
            case InputIo.InspectionHeatSink2Present:
                await SetSeatedCarrierAsync(io, io,
                    InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
                break;
        }

        var run = conveyor.RunAsync();
        await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
        // HS1 alone must not complete or restart the HS2 arrival wait.
        switch (missingInput)
        {
            case InputIo.PcbPlacementHeatSink2Present:
                io.SetInput(InputIo.PcbPlacementHeatSink1Present, true);
                break;
            case InputIo.BoltFasteningHeatSink2Present:
                io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
                break;
            case InputIo.InspectionHeatSink2Present:
                io.SetInput(InputIo.InspectionHeatSink1Present, true);
                break;
        }
        var error = await Assert.ThrowsAsync<IoTimeoutException>(
            () => run.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(new IoTimeoutException(missingInput, true, 200).Message, error.Message);
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
        Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
        Assert.False(io.GetOutput(OutputIo.PcbPlacementBackupPlateUp));
        Assert.False((CreateFasteningBackup(io, seated: false).BackupPlate == StationCylinderState.Up));
        Assert.False(io.GetOutput(OutputIo.InspectionBackupPlateUp));
    }

    [Theory]
    [InlineData(InputIo.PcbPlacementHeatSink1Present, OutputIo.PcbPlacementBackupPlateUp,
            OutputIo.PcbPlacementStopperUp)]
    [InlineData(InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp,
            OutputIo.BoltFasteningStopperUp)]
    [InlineData(InputIo.InspectionHeatSink1Present, OutputIo.InspectionBackupPlateUp,
            OutputIo.InspectionStopperUp)]
    public async Task ForwardTransferWaitsForHeatSink2ThenPushesAgainstStopperForConfiguredDelay(
        InputIo destination,
        OutputIo backupPlate,
        OutputIo stopper)
    {
        var io = CreateIo(timeoutMilliseconds: 1_000);
        io.Initialize();
        Assert.Equal(3.0, new ConveyorSettings().CarrierStopDelaySeconds);
        Assert.Equal(5.0, new ConveyorSettings().TransferTimeoutSeconds);
        var settings = new ConveyorSettings { CarrierStopDelaySeconds = 0.2 };
        var conveyor = CreateConveyor(
            io,
            placementEnabled: destination != InputIo.BoltFasteningHeatSink1Present,
            boltFasteningEnabled: destination != InputIo.InspectionHeatSink1Present,
            settings: settings);
        var transferState = destination switch
        {
            InputIo.PcbPlacementHeatSink1Present => MainConveyorState.ReceivingFrontCarrier,
            InputIo.BoltFasteningHeatSink1Present => MainConveyorState.MovingPcbPlacementToBoltFastening,
            _ => MainConveyorState.MovingBoltFasteningToInspection,
        };
        if (destination == InputIo.PcbPlacementHeatSink1Present)
        {
            io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
        }
        else
        {
            await SetSeatedCarrierAsync(
                io,
                io,
                destination == InputIo.BoltFasteningHeatSink1Present
                    ? InputIo.PcbPlacementHeatSink1Present
                    : InputIo.BoltFasteningHeatSink1Present,
                destination == InputIo.BoltFasteningHeatSink1Present
                    ? OutputIo.PcbPlacementBackupPlateUp
                    : OutputIo.BoltFasteningBackupPlateUp);
        }

        var elapsed = new Stopwatch();
        var stopped = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var raisedWhileRunning = false;
        var raisedEmptyPlate = false;
        var stopperLoweredWhileRunning = false;
        io.OutputChanged += (output, value) =>
        {
            if (output == OutputIo.MainConveyorRun && !value && elapsed.IsRunning)
                stopped.TrySetResult(elapsed.Elapsed);
            if (output == backupPlate && value && io.GetOutput(OutputIo.MainConveyorRun))
                raisedWhileRunning = true;
            if (value && output is OutputIo.PcbPlacementBackupPlateUp
                or OutputIo.BoltFasteningBackupPlateUp
                or OutputIo.InspectionBackupPlateUp)
            {
                var carrier = output switch
                {
                    OutputIo.PcbPlacementBackupPlateUp => InputIo.PcbPlacementHeatSink1Present,
                    OutputIo.BoltFasteningBackupPlateUp => InputIo.BoltFasteningHeatSink1Present,
                    _ => InputIo.InspectionHeatSink1Present,
                };
                raisedEmptyPlate |= !io.GetInput(carrier);
            }
            if (output == stopper && !value && io.GetOutput(OutputIo.MainConveyorRun))
                stopperLoweredWhileRunning = true;
        };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = conveyor.RunAsync(cancellation.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            await Task.Delay(io.TimeoutMilliseconds + 100);
            Assert.False(run.IsCompleted);
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.Equal(transferState, conveyor.Step);
            Assert.True(io.GetOutput(OutputIo.MainConveyorForward));
            Assert.False(io.GetOutput(backupPlate));
            Assert.True(io.GetOutput(stopper));
            io.SetInput(InputIo.MainConveyorEntryCarrierDetected, false);
            VirtualTestSupport.SetCarrier(io, InputIo.PcbPlacementHeatSink1Present, false);
            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, false);
            var second = destination switch
            {
                InputIo.PcbPlacementHeatSink1Present => InputIo.PcbPlacementHeatSink2Present,
                InputIo.BoltFasteningHeatSink1Present => InputIo.BoltFasteningHeatSink2Present,
                _ => InputIo.InspectionHeatSink2Present,
            };
            io.SetInput(destination, true);
            await Task.Delay(300);
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(io.GetOutput(backupPlate));
            elapsed.Start();
            io.SetInput(second, true);
            io.SetInput(second, false);
            io.SetInput(destination, false);
            await Task.Delay(50);
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(run.IsCompleted);
            io.SetInput(destination, true);

            var delay = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(delay >= TimeSpan.FromSeconds(0.18), $"Stopped after {delay.TotalSeconds:F3} s.");
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            if (destination == InputIo.InspectionHeatSink1Present)
            {
                Assert.True(await WaitUntilAsync(
                    () => conveyor.Step is MainConveyorState.WaitingForInspection,
                    TimeSpan.FromSeconds(1)));
                Assert.False(io.GetOutput(backupPlate));
                Assert.True(io.GetOutput(stopper));
            }
            else
            {
                await WaitForSupportAsync(io, backupPlate, true);
                Assert.Equal(transferState, conveyor.Step);
            }
            Assert.False(raisedWhileRunning);
            Assert.False(raisedEmptyPlate);
            Assert.False(stopperLoweredWhileRunning);
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task InspectionReceivingDoesNotTreatNgDetectionAsHeldCarrier()
    {
        var io = CreateIo();
        io.Initialize();
        await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.InspectionBackupPlateUp, true);
        io.SetInput(InputIo.NgCarrierPickupUp, false);
        io.SetInput(InputIo.NgCarrierPickupDown, true);
        io.SetInput(InputIo.NgCarrierDetected, true);
        await SetSeatedCarrierAsync(
            io, io, InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        var conveyor = CreateConveyor(io, boltFasteningEnabled: false);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = conveyor.RunAsync(cancellation.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            Assert.True(io.GetInput(InputIo.NgCarrierDetected));
            Assert.False(io.GetOutput(OutputIo.PcbPlacementBackupPlateUp));
            Assert.False((CreateFasteningBackup(io, seated: false).BackupPlate == StationCylinderState.Up));
            Assert.False(io.GetOutput(OutputIo.InspectionBackupPlateUp));
            Assert.False(io.GetInput(InputIo.NgCarrierPickupUp));
            Assert.True(io.GetInput(InputIo.NgCarrierPickupDown));

            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, false);
            io.SetInputs(
                (InputIo.InspectionHeatSink1Present, true),
                (InputIo.InspectionHeatSink2Present, true));
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, false);
            Assert.True(io.GetInput(InputIo.InspectionBackupPlateDown));
            Assert.True(io.GetInput(InputIo.InspectionStopperUp));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedInspectionArrivalRetainsFasteningNg(bool stopAtArrival)
    {
        var io = CreateIo();
        var source = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var destination = CreateInspectionStation(io);
        var conveyor = new MainConveyor(
            io, new ConveyorSettings { CarrierStopDelaySeconds = 30 }, new OperationCancellation(),
            BackupPlateStation.CreatePcbPlacement(io), source, destination,
            new UnitSettings { Inspection = true });
        io.Initialize();
        await SetSeatedCarrierAsync(
            io, io, InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        var originalJob = source.CurrentJob;
        var assembly = source.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.RecordBolt(FasteningHead.Shooting, VirtualTestSupport.BoltId(1), new BoltResult(false, 1.25));
        source.Complete(originalJob);
        var pushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conveyor.Trace += message =>
        {
            if (message.Contains("target=seating push", StringComparison.Ordinal))
                pushing.TrySetResult();
        };
        io.InputChanged += (input, value) =>
        {
            if (stopAtArrival && input == InputIo.InspectionHeatSink2Present && value)
                conveyor.Stop();
        };
        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, false);
            io.SetInputs(
                (InputIo.InspectionHeatSink1Present, true),
                (InputIo.InspectionHeatSink2Present, true));
            if (!stopAtArrival)
                await pushing.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }

        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.Equal(originalJob.Id, destination.Station.CurrentJob.Id);
        Assert.Same(assembly, Assert.Single(destination.Station.Assemblies));
        Assert.False(destination.Station.Completed);
        // Subsequent result updates must not erase the fastening NG.
        foreach (var slot in Enum.GetValues<HeatSinkSlot>().Where(destination.Station.IsHeatSinkPresent))
        {
            var inspected = destination.Station.GetAssembly(slot);
            inspected.CompleteInspection();
        }
        destination.Station.Complete(destination.Station.CurrentJob);
        Assert.True(destination.HasNg);
        Assert.True(destination.RouteToNg);
    }

    [Fact]
    public async Task TemporarySensorLossDuringSeatingKeepsDepartingResults()
    {
        var io = CreateIo();
        var source = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var destination = CreateInspectionStation(io);
        var conveyor = new MainConveyor(
            io, new ConveyorSettings { CarrierStopDelaySeconds = 0.2 }, new OperationCancellation(),
            BackupPlateStation.CreatePcbPlacement(io), source, destination,
            new UnitSettings { Inspection = true });
        io.Initialize();
        await SetSeatedCarrierAsync(
            io, io, InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        var originalJob = source.CurrentJob;
        var assembly = source.GetAssembly(HeatSinkSlot.HeatSink1);
        source.Complete(originalJob);
        conveyor.Trace += message =>
        {
            if (!message.Contains("target=seating push", StringComparison.Ordinal))
                return;
            // Both edges occur before the transfer resumes its asynchronous wait.
            io.SetInput(InputIo.InspectionHeatSink2Present, false);
            io.SetInput(InputIo.InspectionHeatSink2Present, true);
        };
        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, false);
            io.SetInput(InputIo.InspectionHeatSink2Present, true);
            Assert.True(await WaitUntilAsync(
                () => destination.Station.CurrentJob.Id == originalJob.Id,
                TimeSpan.FromSeconds(2)));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.Same(assembly, Assert.Single(destination.Station.Assemblies));
            Assert.False(destination.Station.Completed);
            Assert.Empty(source.Assemblies);
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ActiveTransferKeepsOriginalResultsWhenSourceGetsAnotherCarrier()
    {
        var io = CreateIo();
        IIoService signals = io;
        var source = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var destination = CreateInspectionStation(io);
        var conveyor = new MainConveyor(
            io, new ConveyorSettings { CarrierStopDelaySeconds = 0 }, new OperationCancellation(),
            BackupPlateStation.CreatePcbPlacement(io), source, destination,
            new UnitSettings { Inspection = false });
        io.Initialize();
        await SetSeatedCarrierAsync(
            io, signals, InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        var originalJob = source.CurrentJob;
        var assembly = source.GetAssembly(HeatSinkSlot.HeatSink1);
        var result = assembly.RecordBolt(FasteningHead.Shooting, VirtualTestSupport.BoltId(1), new(false, 1.25));
        source.Complete(originalJob);
        var runningWhenTransferred = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        destination.Station.Changed += () =>
        {
            if (destination.Station.CurrentJob.Id == originalJob.Id)
                runningWhenTransferred.TrySetResult(io.GetOutput(OutputIo.MainConveyorRun));
        };
        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, false);
            source.ClearJob(); // A separate commanded receipt owns the next carrier.
            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
            var nextJob = source.CurrentJob;
            Assert.NotSame(originalJob, nextJob);
            await source.SeatAsync(default);
            // The equipment's HS1 pulses several times before HS2 confirms arrival.
            for (var pulse = 0; pulse < 3; pulse++)
            {
                io.SetInput(InputIo.InspectionHeatSink1Present, true);
                io.SetInput(InputIo.InspectionHeatSink1Present, false);
            }
            io.SetInputs(
                (InputIo.InspectionHeatSink1Present, false),
                (InputIo.InspectionHeatSink2Present, true));
            // Result subscribers must not run while the physical transfer is still powered.
            Assert.False(await runningWhenTransferred.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(destination.IsAtInspectionPosition);

            Assert.Equal(originalJob.Id, destination.Station.CurrentJob.Id);
            Assert.Same(assembly, Assert.Single(destination.Station.Assemblies));
            Assert.Same(result, assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)]);
            Assert.True(destination.HasNg);
            Assert.Same(nextJob, source.CurrentJob);
            Assert.Empty(source.Assemblies);
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ConveyorStaysOffIfS2StopsBetweenHeightsDuringRelease()
    {
        var io = CreateIo();
        var source = CreateFasteningBackup(io);
        var conveyor = new MainConveyor(io, new(), new(), BackupPlateStation.CreatePcbPlacement(io),
            source, CreateInspectionStation(io), new UnitSettings { Inspection = false });
        io.Initialize();
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        source.Complete(source.CurrentJob);
        var motion = (VirtualMotionService)source.Motion!.Feedback;
        motion.MovingChanged += moving =>
        {
            if (!moving)
                motion.SetAxisPosition(MotionAxis.Z, 1, homed: true);
        };
        var beltStarted = false;
        io.OutputChanged += (output, on) => beltStarted |= output == OutputIo.MainConveyorRun && on;

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<MotionInterlockException>(() => conveyor.RunAsync(stop.Token));
        Assert.Equal(StationCylinderState.Between, source.BackupPlate);
        Assert.False(beltStarted);
    }

    [Fact]
    public async Task TransferOwnsSourceLoweringThroughInspectionArrival()
    {
        var io = CreateIo();
        var source = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var destination = CreateInspectionStation(io);
        var conveyor = new MainConveyor(
            io, new ConveyorSettings { CarrierStopDelaySeconds = 0 }, new OperationCancellation(),
            BackupPlateStation.CreatePcbPlacement(io), source, destination,
            new UnitSettings { Inspection = false });
        io.Initialize();
        await SetSeatedCarrierAsync(
            io, io, InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.BoltFasteningStopperUp, true);
        Assert.True(source.CarrierSeated);
        source.Complete(source.CurrentJob);
        Assert.True(source.Completed);
        io.AutoResponseEnabled = false;
        var inspectionWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conveyor.Trace += message =>
        {
            if (message.StartsWith("Waiting for feedback / work change:", StringComparison.Ordinal)
                && message.Contains(nameof(MainConveyorState.WaitingForInspection), StringComparison.Ordinal))
                inspectionWaiting.TrySetResult();
        };
        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.InspectionStopperUp, true);
            Assert.True((CreateFasteningBackup(io, seated: false).BackupPlate == StationCylinderState.Up));
            Assert.True(source.CarrierSeated);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.Equal(MainConveyorState.MovingBoltFasteningToInspection, conveyor.Step);

            io.SetInputs(
                (InputIo.InspectionStopperDown, false),
                (InputIo.InspectionStopperUp, true));
            await WaitForSupportAsync(io, OutputIo.BoltFasteningBackupPlateUp, false);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.Equal(MainConveyorState.MovingBoltFasteningToInspection, conveyor.Step);

            Assert.False(io.GetOutput(OutputIo.BoltFasteningStopperUp));
            Assert.True(io.GetInput(InputIo.BoltFasteningStopperUp));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            io.SetInputs(
                (InputIo.BoltFasteningStopperUp, false),
                (InputIo.BoltFasteningStopperDown, true));
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            io.SetInput(InputIo.BoltFasteningHeatSink1Present, false);
            Assert.Equal(MainConveyorState.MovingBoltFasteningToInspection, conveyor.Step);
            Assert.Equal(MainConveyorState.Running, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));

            io.SetInputs(
                (InputIo.InspectionHeatSink1Present, true),
                (InputIo.InspectionHeatSink2Present, true));
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, false);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.True(await WaitUntilAsync(
                () => conveyor.Step is MainConveyorState.WaitingForInspection,
                TimeSpan.FromSeconds(1)));
            await inspectionWaiting.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
            io.SetInput(InputIo.MainConveyorAvailableFromFront2, true);
            Assert.Equal(MainConveyorState.WaitingForInspection, conveyor.Step);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            io.SetInput(InputIo.MainConveyorAvailableFromFront2, false);
            Assert.True(destination.IsAtInspectionPosition);
            Assert.False(io.GetOutput(OutputIo.InspectionBackupPlateUp));
            Assert.True(io.GetOutput(OutputIo.InspectionStopperUp));
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.False(destination.InspectionRequested);
        Assert.Null(conveyor.Step);
        Assert.Equal(MainConveyorState.PreparingInspectionCarrier, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledStationLowersOnceAndKeepsTransferringWhileSourceSensorStaysOn(bool fastening)
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(
            io, placementEnabled: fastening, boltFasteningEnabled: !fastening);
        var sourceInput = fastening
            ? InputIo.BoltFasteningHeatSink1Present
            : InputIo.PcbPlacementHeatSink1Present;
        var sourcePlate = fastening
            ? OutputIo.BoltFasteningBackupPlateUp
            : OutputIo.PcbPlacementBackupPlateUp;
        var destinationInput = fastening
            ? InputIo.InspectionHeatSink2Present
            : InputIo.BoltFasteningHeatSink2Present;
        var destinationPlate = fastening
            ? OutputIo.InspectionBackupPlateUp
            : OutputIo.BoltFasteningBackupPlateUp;
        var transferState = fastening
            ? MainConveyorState.MovingBoltFasteningToInspection
            : MainConveyorState.MovingPcbPlacementToBoltFastening;
        var raises = 0;
        var lowers = 0;
        io.Initialize();
        io.SetInput(sourceInput, true);
        if (fastening)
        {
            var backup = CreateFasteningBackup(io, seated: false);
            backup.Motion!.Feedback.MovingChanged += moving =>
            {
                if (!moving)
                    return;
                if (backup.Motion.Feedback.Position.Z == 0)
                    raises++;
                else
                    lowers++;
            };
        }
        io.OutputChanged += (output, on) =>
        {
            if (output != sourcePlate)
                return;
            if (on)
                raises++;
            else
                lowers++;
        };

        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            Assert.True(io.GetInput(sourceInput));
            Assert.Equal(transferState, conveyor.Step);
            // Leave the source input ON long enough for a reseating loop to show itself.
            await Task.Delay(800);
            Assert.False(run.IsCompleted);
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(io.GetOutput(sourcePlate));
            Assert.Equal(1, raises);
            Assert.Equal(1, lowers);

            io.SetInput(sourceInput, false);
            io.SetInput(destinationInput, true);
            if (fastening)
            {
                await WaitForOutputAsync(io, OutputIo.MainConveyorRun, false);
                Assert.False(io.GetOutput(destinationPlate));
                Assert.True(io.GetInput(InputIo.InspectionBackupPlateDown));
                Assert.True(io.GetInput(InputIo.InspectionStopperUp));
            }
            else
            {
                await WaitForSupportAsync(io, destinationPlate, true);
            }
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.Equal(1, raises);
            Assert.Equal(1, lowers);
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task DestinationPreparationFailureLeavesSourceCarrierRaised()
    {
        var io = CreateIo(timeoutMilliseconds: 1_000);
        var conveyor = CreateConveyor(io, boltFasteningEnabled: false);
        io.Initialize();
        await SetSeatedCarrierAsync(
            io, io, InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        io.AutoResponseEnabled = false;
        var releasedSource = false;
        var ran = false;
        io.OutputChanged += (output, on) =>
        {
            releasedSource |= output == OutputIo.BoltFasteningBackupPlateUp && !on;
            ran |= output == OutputIo.MainConveyorRun && on;
        };

        await Assert.ThrowsAsync<IoTimeoutException>(() => conveyor.RunAsync());

        Assert.False(releasedSource);
        Assert.False(ran);
        Assert.True((CreateFasteningBackup(io, seated: false).BackupPlate == StationCylinderState.Up));
        Assert.True(io.GetInput(InputIo.BoltFasteningHeatSink1Present));
        Assert.Equal(MainConveyorState.MovingBoltFasteningToInspection, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));
    }

    [Fact]
    public async Task CompletedRearCarrierMovesBeforeWaitingInfeed()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io, placementEnabled: false, boltFasteningEnabled: false, inspectionEnabled: false);
        io.Initialize();
        await SetSeatedCarrierAsync(
            io, io, InputIo.PcbPlacementHeatSink1Present, OutputIo.PcbPlacementBackupPlateUp);
        await SetSeatedCarrierAsync(
            io, io, InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);

        Assert.Equal(MainConveyorState.MovingBoltFasteningToInspection, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));

        VirtualTestSupport.SetCarrier(io, InputIo.PcbPlacementHeatSink1Present, false);
        await SetSeatedCarrierAsync(
            io, io, InputIo.InspectionHeatSink1Present, OutputIo.InspectionBackupPlateUp);
        io.SetInput(InputIo.MainConveyorReadyFromRear, true);
        Assert.Equal(MainConveyorState.DischargingInspectionCarrier, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));

        io.SetInput(InputIo.MainConveyorReadyFromRear, false);
        Assert.Equal(MainConveyorState.ReceivingFrontCarrier, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));
    }

    [Fact]
    public async Task InterruptedTransferKeepsPendingResultsWithoutMovingThemOnLaterInput()
    {
        var io = CreateIo();
        var source = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var destination = CreateInspectionStation(io);
        var conveyor = new MainConveyor(
            io, new ConveyorSettings { CarrierStopDelaySeconds = 0 }, new OperationCancellation(),
            BackupPlateStation.CreatePcbPlacement(io), source, destination,
            new UnitSettings { Inspection = false });
        io.Initialize();
        await SetSeatedCarrierAsync(io, io, InputIo.BoltFasteningHeatSink1Present, OutputIo.BoltFasteningBackupPlateUp);
        var job = source.CurrentJob;
        var assembly = source.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.RecordBolt(FasteningHead.Shooting, VirtualTestSupport.BoltId(1), new BoltResult(false, 1.25));
        source.Complete(job);
        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, false);
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }

        Assert.Same(job, source.CurrentJob);
        Assert.Same(assembly, Assert.Single(source.Assemblies));
        VirtualTestSupport.SetCarrier(io, InputIo.InspectionHeatSink1Present, true);
        using var restartStop = new CancellationTokenSource();
        var restarted = conveyor.RunAsync(restartStop.Token);
        try
        {
            Assert.True(await WaitUntilAsync(
                () => destination.IsAtInspectionPosition, TimeSpan.FromSeconds(2)));
            Assert.False(io.GetOutput(OutputIo.InspectionBackupPlateUp));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        }
        finally
        {
            restartStop.Cancel();
            await restarted.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Same(assembly, Assert.Single(source.Assemblies));
        Assert.Empty(destination.Station.Assemblies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetectedCarriersSeatIndependentlyAndReleaseOnlyCompletedWork(bool twoCarriers)
    {
        var io = CreateIo();
        var placement = BackupPlateStation.CreatePcbPlacement(io);
        var fastening = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var conveyor = new MainConveyor(
            io,
            new ConveyorSettings { CarrierStopDelaySeconds = 0 },
            new OperationCancellation(),
            placement,
            fastening,
            CreateInspectionStation(io),
            new UnitSettings { Inspection = false });
        io.Initialize();
        await placement.SetStopperUpAsync(true, default);
        if (twoCarriers)
            await fastening.SetStopperUpAsync(true, default);
        io.AutoResponseEnabled = false;
        io.SetInput(InputIo.PcbPlacementHeatSink1Present, true);
        if (twoCarriers)
            io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        var beltStarted = false;
        io.OutputChanged += (output, on) =>
        {
            beltStarted |= on && output == OutputIo.MainConveyorRun;
        };

        var run = conveyor.RunAsync();
        try
        {
            await WaitForOutputAsync(io, OutputIo.PcbPlacementBackupPlateUp, true);
            // S2 can seat while S1 still waits for its plate sensor.
            if (twoCarriers)
            {
                await WaitForOutputAsync(io, OutputIo.BoltFasteningStopperUp, false);
                Assert.True(fastening.CarrierSeated);
                Assert.False(placement.CarrierSeated);
                io.SetInputs(
                    (InputIo.BoltFasteningStopperUp, false),
                    (InputIo.BoltFasteningStopperDown, true));
            }
            else
            {
                Assert.Equal(StationCylinderState.Down, fastening.BackupPlate);
            }
            io.SetInputs(
                (InputIo.PcbPlacementBackupPlateDown, false),
                (InputIo.PcbPlacementBackupPlateUp, true));
            await WaitForOutputAsync(io, OutputIo.PcbPlacementStopperUp, false);
            io.SetInputs(
                (InputIo.PcbPlacementStopperUp, false),
                (InputIo.PcbPlacementStopperDown, true));

            Assert.True(placement.CarrierSeated);
            Assert.False(placement.Completed);
            Assert.Equal(twoCarriers, fastening.CarrierSeated);
            Assert.False(beltStarted);

            if (twoCarriers)
            {
                io.AutoResponseEnabled = true;
                Assert.False(fastening.Completed);
                Assert.False(beltStarted);

                fastening.Complete(fastening.CurrentJob);
                await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
                Assert.True(placement.CarrierSeated);
                Assert.False(placement.Completed);
                Assert.Equal(StationCylinderState.Down, fastening.BackupPlate);
            }
        }
        finally
        {
            conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task NgCarrierWaitsAtInspectionForNgRemoval()
    {
        var virtualIo = CreateIo();
        IIoService io = virtualIo;
        _ = new VirtualMachine(virtualIo, [], CreateFasteningBackup(virtualIo, seated: false).Motion!.Feedback, 0);
        var placementWork = BackupPlateStation.CreatePcbPlacement(io);
        var boltWork = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var inspectionWork = CreateInspectionStation(io);
        var conveyor = new MainConveyor(
            io,
            new ConveyorSettings { CarrierStopDelaySeconds = 0 },
            new OperationCancellation(),
            placementWork,
            boltWork,
            inspectionWork,
            new UnitSettings());
        using var cancellation = new CancellationTokenSource();

        io.Initialize();
        await SetSeatedCarrierAsync(
            virtualIo,
            io,
            InputIo.BoltFasteningHeatSink1Present,
            OutputIo.BoltFasteningBackupPlateUp);
        virtualIo.SetInput(InputIo.BoltFasteningHeatSink2Present, true);
        var assembly = boltWork.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.RecordBolt(FasteningHead.Shooting, VirtualTestSupport.BoltId(1), new BoltResult(false, 0));
        boltWork.Complete(boltWork.CurrentJob);
        virtualIo.SetInput(InputIo.MainConveyorReadyFromRear, true);
        var frontReadyBeforeTransfer = false;
        io.OutputChanged += (output, value) =>
        {
            if (output == OutputIo.MainConveyorReadyToFront2
                && value
                && !io.GetInput(InputIo.InspectionHeatSink1Present))
            {
                frontReadyBeforeTransfer = true;
            }
        };

        var run = conveyor.RunAsync(cancellation.Token);
        Assert.True(await WaitUntilAsync(() => inspectionWork.IsAtInspectionPosition, TimeSpan.FromSeconds(3)));
        assembly.CompleteInspection();
        inspectionWork.Station.Complete(inspectionWork.Station.CurrentJob);
        await Task.Delay(100);

        Assert.True(io.GetInput(InputIo.InspectionHeatSink1Present));
        Assert.Same(assembly, Assert.Single(inspectionWork.Station.Assemblies));
        Assert.Empty(boltWork.Assemblies);
        Assert.True(inspectionWork.HasNg);
        Assert.False(frontReadyBeforeTransfer);
        Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));

        cancellation.Cancel();
        await run;
    }

    [Fact]
    public async Task DisabledNgTransferLetsNgCarrierLeaveAtRear()
    {
        var virtualIo = CreateIo();
        IIoService io = virtualIo;
        _ = new VirtualMachine(virtualIo, [], CreateFasteningBackup(virtualIo, seated: false).Motion!.Feedback, 0);
        var units = new UnitSettings { PcbPlacement = false, BoltFastening = false };
        var inspectionWork = CreateInspectionStation(io, units);
        var conveyor = new MainConveyor(
            io,
            new ConveyorSettings { CarrierStopDelaySeconds = 0 },
            new OperationCancellation(),
            BackupPlateStation.CreatePcbPlacement(io),
            VirtualTestSupport.CreateFasteningBackup(io, seated: false),
            inspectionWork,
            units);
        var discharged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.InputChanged += (input, value) =>
        {
            if (input == InputIo.MainConveyorReadyFromRear && !value
                && io.GetOutput(OutputIo.MainConveyorRun))
            {
                discharged.TrySetResult();
            }
        };

        io.Initialize();
        virtualIo.SetInput(InputIo.InspectionHeatSink1Present, true);
        await SetSeatedCarrierAsync(
            virtualIo,
            io,
            InputIo.InspectionHeatSink1Present,
            OutputIo.InspectionBackupPlateUp);
        var assembly = inspectionWork.Station.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.PcbBarcode = null;
        assembly.CompleteInspection();
        inspectionWork.Station.Complete(inspectionWork.Station.CurrentJob);
        Assert.True(inspectionWork.HasNg);
        virtualIo.SetInput(InputIo.MainConveyorAvailableFromFront2, false);
        virtualIo.SetInput(InputIo.MainConveyorReadyFromRear, false);
        Assert.NotEqual(MainConveyorState.DischargingInspectionCarrier, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));
        units.Inspection = false;
        Assert.Equal(MainConveyorState.WaitingForRearEquipment, conveyor.GetNextStep(io.GetOutput(OutputIo.MainConveyorRun)));

        using var cancellation = new CancellationTokenSource();
        var run = conveyor.RunAsync(cancellation.Token);
        try
        {
            Assert.True(await WaitUntilAsync(
                () => io.GetOutput(OutputIo.MainConveyorAvailableToRear),
                TimeSpan.FromSeconds(1)));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.True(io.GetInput(InputIo.InspectionHeatSink1Present));
            Assert.False(discharged.Task.IsCompleted);

            virtualIo.SetInput(InputIo.MainConveyorReadyFromRear, true);
            await discharged.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, false);
        }
        finally
        {
            cancellation.Cancel();
            await run;
        }

        Assert.False(io.GetInput(InputIo.InspectionHeatSink1Present));
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
    }

    [Fact]
    public async Task BlockedRearDischargeDoesNotBlockFrontReceiving()
    {
        var virtualIo = CreateIo();
        IIoService io = virtualIo;
        _ = new VirtualMachine(virtualIo, [], CreateFasteningBackup(virtualIo, seated: false).Motion!.Feedback, 0);
        var conveyor = CreateConveyor(io, inspectionEnabled: false);
        using var cancellation = new CancellationTokenSource();

        io.Initialize();
        virtualIo.SetInput(InputIo.MainConveyorAvailableFromFront2, false);
        virtualIo.SetInput(InputIo.MainConveyorReadyFromRear, false);
        virtualIo.SetInput(InputIo.InspectionBackupPlateDown, false);
        virtualIo.SetInput(InputIo.InspectionBackupPlateUp, true);
        virtualIo.SetInput(InputIo.InspectionHeatSink1Present, true);
        VirtualTestSupport.SetCarrier(virtualIo, InputIo.InspectionHeatSink1Present, true);

        var run = conveyor.RunAsync(cancellation.Token);
        await WaitForOutputAsync(io, OutputIo.MainConveyorAvailableToRear, true);

        await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, true);

        virtualIo.SetInput(InputIo.MainConveyorAvailableFromFront2, true);
        await io.WaitForInputAsync(InputIo.PcbPlacementBackupPlateUp, true);
        await io.WaitForInputAsync(InputIo.PcbPlacementStopperDown, true);
        await WaitForOutputAsync(io, OutputIo.MainConveyorAvailableToRear, true);

        Assert.True(io.GetInput(InputIo.PcbPlacementHeatSink1Present));
        Assert.True(io.GetInput(InputIo.InspectionHeatSink1Present));
        Assert.True(io.GetOutput(OutputIo.MainConveyorAvailableToRear));

        cancellation.Cancel();
        await run;
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 0.2)]
    [InlineData(true, 0.2)]
    public async Task DischargeStopsAfterRearReadyOffDelay(bool teaching, double delaySeconds)
    {
        var settings = new ConveyorSettings { RearSmemaOffDelaySeconds = delaySeconds };
        var (io, conveyor) = await PrepareRearDischargeAsync(settings);
        io.SetInput(InputIo.AutoMode, teaching);
        if (teaching)
        {
            io.SetInput(InputIo.MainConveyorReadyFromRear, false);
            conveyor.TestDownstreamReady = true;
        }
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
            await Task.Delay(50);
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun)); // S3 clearing alone does not stop discharge.
            Assert.True(io.GetOutput(OutputIo.MainConveyorNormalSpeed));
            var elapsed = Stopwatch.StartNew();
            if (teaching)
                conveyor.TestDownstreamReady = false;
            else
                io.SetInput(InputIo.MainConveyorReadyFromRear, false);
            if (delaySeconds > 0)
            {
                await Task.Delay(40);
                Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            }
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, false);
            Assert.True(elapsed.Elapsed.TotalSeconds >= delaySeconds - 0.02);
            await WaitForOutputAsync(io, OutputIo.MainConveyorAvailableToRear, false);
            Assert.False(io.GetOutput(OutputIo.MainConveyorNormalSpeed));
            Assert.False(run.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task DischargeObservesRearReadyOffPulseDuringMotorStart()
    {
        var settings = new ConveyorSettings { RearSmemaOffDelaySeconds = 0.2 };
        var (io, conveyor) = await PrepareRearDischargeAsync(settings);
        var elapsed = new Stopwatch();
        var stopped = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.MainConveyorRun && !on && elapsed.IsRunning)
                stopped.TrySetResult(elapsed.Elapsed);
            if (output != OutputIo.MainConveyorRun || !on)
                return;
            SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
            elapsed.Start();
            io.SetInput(InputIo.MainConveyorReadyFromRear, false);
            io.SetInput(InputIo.MainConveyorReadyFromRear, true);
        };
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            var stopDelay = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(stopDelay >= TimeSpan.FromSeconds(0.18), $"Stopped after {stopDelay.TotalSeconds:F3} s.");
            await WaitForOutputAsync(io, OutputIo.MainConveyorAvailableToRear, false);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task DischargeDoesNotStartIfRearReadyDropsWhileReleasingSupport()
    {
        var (io, conveyor) = await PrepareRearDischargeAsync();
        var started = false;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.InspectionBackupPlateUp && !on)
                io.SetInput(InputIo.MainConveyorReadyFromRear, false);
            if (output == OutputIo.MainConveyorRun && on)
                started = true;
        };
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorAvailableToRear, false);
            Assert.False(started);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task DischargeTimesOutWhenRearReadyNeverTurnsOff()
    {
        var settings = new ConveyorSettings { TransferTimeoutSeconds = 0.2 };
        var (io, conveyor) = await PrepareRearDischargeAsync(settings);
        var error = await Assert.ThrowsAsync<IoTimeoutException>(() => conveyor.RunAsync());
        Assert.Equal(new IoTimeoutException(
            InputIo.MainConveyorReadyFromRear, false, 200).Message, error.Message);
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DischargeRequiresPickupClearanceBeforeAndAfterSupportRelease(bool duringRelease)
    {
        var (io, conveyor) = await PrepareRearDischargeAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var started = false;
        var released = false;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.InspectionBackupPlateUp && !on)
                released = true;
            if (duringRelease && output == OutputIo.InspectionBackupPlateUp && !on)
            {
                io.SetInput(InputIo.NgCarrierPickupUp, false);
            }
            if (output == OutputIo.MainConveyorRun && on)
            {
                started = true;
                stop.Cancel();
            }
        };
        conveyor.StepChanged += () =>
        {
            if (!duringRelease && conveyor.Step is MainConveyorState.DischargingInspectionCarrier)
                io.SetInput(InputIo.NgCarrierPickupUp, false);
        };

        await Assert.ThrowsAsync<MotionInterlockException>(
            () => conveyor.RunAsync(stop.Token));
        Assert.False(started);
        Assert.Equal(duringRelease, released);
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedDischargeDoesNotResumeRemainingDelay(bool cancel)
    {
        var (io, conveyor) = await PrepareRearDischargeAsync(
            new ConveyorSettings { RearSmemaOffDelaySeconds = 5 });
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
            io.SetInput(InputIo.MainConveyorReadyFromRear, false);
            await Task.Delay(50);
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
        }
        finally
        {
            if (cancel)
                stop.Cancel();
            else
                conveyor.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));

        io.SetInput(InputIo.MainConveyorReadyFromRear, true);
        var started = false;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.MainConveyorRun && on)
                started = true;
        };
        using var restartStop = new CancellationTokenSource();
        var restarted = conveyor.RunAsync(restartStop.Token);
        try
        {
            await Task.Delay(100);
            Assert.False(started);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.Equal(MainConveyorState.WaitingForFrontCarrier, conveyor.Step);
        }
        finally
        {
            restartStop.Cancel();
            await restarted.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task FrontReadyRequiresPreparedReceivingStopper()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io);
        io.Initialize();
        await conveyor.PrepareEmptyStationsAsync(default);
        Assert.True(io.GetInput(InputIo.PcbPlacementStopperDown));
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, true);
            Assert.True(io.GetInput(InputIo.PcbPlacementStopperUp),
                "Front Ready is ON while S1 stopper is still DOWN.");
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task FrontReadyAndRearAvailableFollowTheirOwnCarrierConditions()
    {
        var (io, conveyor) = await PrepareRearDischargeAsync();
        io.SetInput(InputIo.MainConveyorReadyFromRear, false);
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, true);
            Assert.True(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));

            SetCarrier(io, InputIo.PcbPlacementHeatSink1Present, true);
            await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, false);
            Assert.True(io.GetOutput(OutputIo.MainConveyorAvailableToRear));

            SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
            await WaitForOutputAsync(io, OutputIo.MainConveyorAvailableToRear, false);
            Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));

            SetCarrier(io, InputIo.PcbPlacementHeatSink1Present, false);
            await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, true);
            Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task RearReadyDropBeforeRunMustNotStartMotor()
    {
        var (io, conveyor) = await PrepareRearDischargeAsync();
        io.SetOutput(OutputIo.MainConveyorNormalSpeed, false);
        var started = false;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.MainConveyorNormalSpeed && on)
                io.SetInput(InputIo.MainConveyorReadyFromRear, false);
            if (output == OutputIo.MainConveyorRun && on)
                started = true;
        };
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorAvailableToRear, false);
            Assert.False(started, "RUN turned ON after Rear Ready had already turned OFF during motor setup.");
            Assert.False(io.GetOutput(OutputIo.MainConveyorNormalSpeed));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task EntryPulseAfterReadyIsNotLost()
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io, settings: new ConveyorSettings
        {
            TransferTimeoutSeconds = 0.1,
            CarrierStopDelaySeconds = 0,
        });
        io.Initialize();
        io.SetInput(InputIo.MainConveyorAvailableFromFront2, true);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.MainConveyorReadyToFront2 && on)
            {
                io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
                io.SetInput(InputIo.MainConveyorEntryCarrierDetected, false);
            }
            if (output == OutputIo.MainConveyorRun && on)
                io.SetInputs((InputIo.PcbPlacementHeatSink1Present, true),
                    (InputIo.PcbPlacementHeatSink2Present, true));
        };
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            Assert.True(await WaitUntilAsync(
                () => run.IsCompleted || io.GetInput(InputIo.PcbPlacementBackupPlateUp),
                TimeSpan.FromSeconds(2)));
            if (run.IsCompleted)
                await run;
            Assert.True(io.GetInput(InputIo.PcbPlacementBackupPlateUp));
        }
        finally
        {
            stop.Cancel();
            if (!run.IsFaulted)
                await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task FrontReceiptWaitingYieldsToRearDischargeBeforeAnyCarrierEnters()
    {
        var (io, conveyor) = await PrepareRearDischargeAsync(new ConveyorSettings
        {
            RearSmemaOffDelaySeconds = 0,
        });
        io.SetInput(InputIo.MainConveyorReadyFromRear, false);
        io.SetInput(InputIo.MainConveyorAvailableFromFront2, false);
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, true);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            io.SetInput(InputIo.MainConveyorReadyFromRear, true);
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            Assert.Equal(MainConveyorState.DischargingInspectionCarrier, conveyor.Step);
            Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
            SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
            io.SetInput(InputIo.MainConveyorReadyFromRear, false);
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, false);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task FrontReadyStaysOnUntilS1SeatedWithoutReselectingTheActiveTransfer()
    {
        var (io, conveyor) = await PrepareRearDischargeAsync(new ConveyorSettings
        {
            CarrierStopDelaySeconds = 0,
        });
        io.SetInput(InputIo.MainConveyorReadyFromRear, false);
        io.SetInput(InputIo.MainConveyorAvailableFromFront2, false);
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(io, OutputIo.MainConveyorReadyToFront2, true);
            var readyOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var rearDropped = false;
            void ObserveRear(OutputIo output, bool value)
            {
                if (output == OutputIo.MainConveyorAvailableToRear && !value)
                    rearDropped = true;
                if (output == OutputIo.MainConveyorReadyToFront2 && !value)
                    readyOff.TrySetResult(!io.GetOutput(OutputIo.MainConveyorRun)
                        && io.GetInput(InputIo.PcbPlacementBackupPlateUp)
                        && io.GetInput(InputIo.PcbPlacementStopperDown));
            }
            io.OutputChanged += ObserveRear;
            // The receipt arms entry detection before READY and keeps running after the pulse.
            io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
            io.SetInput(InputIo.MainConveyorEntryCarrierDetected, false);
            await WaitForOutputAsync(io, OutputIo.MainConveyorRun, true);
            Assert.True(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
            io.SetInput(InputIo.PcbPlacementHeatSink1Present, true);
            await Task.Delay(30);
            Assert.False(rearDropped, "Receiving at S1 must not withdraw the available carrier at S3.");
            Assert.True(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
            Assert.False(io.GetInput(InputIo.PcbPlacementBackupPlateUp));

            // S3 changes do not reselect an in-progress S1 receipt.
            SetCarrier(io, InputIo.InspectionHeatSink1Present, false);
            await Task.Delay(30);
            Assert.Equal(MainConveyorState.ReceivingFrontCarrier, conveyor.Step);
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.True(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
            io.SetInput(InputIo.PcbPlacementHeatSink2Present, true);
            Assert.True(await readyOff.Task.WaitAsync(TimeSpan.FromSeconds(2)),
                "READY must remain ON until the belt stops and S1 seating finishes.");
            io.OutputChanged -= ObserveRear;
            await ((IIoService)io).WaitForInputAsync(InputIo.PcbPlacementBackupPlateUp, true);
            await WaitForOutputAsync(io, OutputIo.MainConveyorAvailableToRear, false);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
        Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
    }

    private static async Task<(VirtualIoService Io, MainConveyor Conveyor)> PrepareRearDischargeAsync(
        ConveyorSettings? settings = null)
    {
        var io = CreateIo();
        var conveyor = CreateConveyor(io, inspectionEnabled: false, settings: settings);
        io.Initialize();
        await SetSeatedCarrierAsync(
            io, io, InputIo.InspectionHeatSink1Present, OutputIo.InspectionBackupPlateUp);
        io.SetInput(InputIo.MainConveyorReadyFromRear, true);
        return (io, conveyor);
    }

    [Fact]
    public async Task ConveyorSpeedFollowsMotorRunAndClearsOnStopResetAndShutdown()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        io.SetOutput(OutputIo.NgConveyorReverse, true);
        await machine.InitializeAsync();
        try
        {
            Assert.False(io.GetOutput(OutputIo.NgConveyorReverse));
            foreach (var (motor, speed) in new[]
            {
                (OutputIo.MainConveyorRun, OutputIo.MainConveyorNormalSpeed),
                (OutputIo.NgConveyorRun, OutputIo.NgConveyorNormalSpeed),
            })
            {
                Assert.False(io.GetOutput(speed));
                using var stop = new CancellationTokenSource();
                var run = motor == OutputIo.MainConveyorRun
                    ? services.GetRequiredService<MainConveyor>().RunMotorAsync(stop.Token)
                    : services.GetRequiredService<IBTM.NgConveyor.NgCarrierConveyor>().RunMotorAsync(stop.Token);
                await WaitForOutputAsync(io, motor, true);
                Assert.True(io.GetOutput(speed));
                stop.Cancel();
                Assert.False(io.GetOutput(motor));
                Assert.False(io.GetOutput(speed));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            }
            io.SetOutput(OutputIo.MainConveyorNormalSpeed, true);
            io.SetOutput(OutputIo.NgConveyorNormalSpeed, true);
            await machine.StopAsync();
            Assert.False(io.GetOutput(OutputIo.MainConveyorNormalSpeed));
            Assert.False(io.GetOutput(OutputIo.NgConveyorNormalSpeed));
            var state = services.GetRequiredService<MachineState>();
            state.SetError(MachineAlarm.MainConveyor);
            io.SetOutput(OutputIo.MainConveyorNormalSpeed, true);
            io.SetOutput(OutputIo.NgConveyorNormalSpeed, true);
            io.SetOutput(OutputIo.NgConveyorReverse, true);
            Assert.True(machine.IsResetAllowed);
            await machine.ResetAsync();
            Assert.Equal(MachineAlarm.None, state.Alarm);
            Assert.False(io.GetOutput(OutputIo.NgConveyorReverse));
            Assert.False(io.GetOutput(OutputIo.MainConveyorNormalSpeed));
            Assert.False(io.GetOutput(OutputIo.NgConveyorNormalSpeed));
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(io.GetOutput(OutputIo.NgConveyorRun));
            io.SetOutput(OutputIo.MainConveyorNormalSpeed, true);
            io.SetOutput(OutputIo.NgConveyorNormalSpeed, true);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
        Assert.False(io.GetOutput(OutputIo.MainConveyorNormalSpeed));
        Assert.False(io.GetOutput(OutputIo.NgConveyorNormalSpeed));
    }
}
