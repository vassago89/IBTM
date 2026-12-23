using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using IBTM.BackupPlate;
using IBTM.BoltFastening;
using IBTM.BoltFeeder;
using IBTM.Core;
using IBTM.Device;
using IBTM.Hantas;
using IBTM.Storage;
using IBTM.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static IBTM.Virtual.Tests.VirtualTestSupport;

namespace IBTM.Virtual.Tests;

public sealed class BoltFasteningTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(false, true)]
    [InlineData(true)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false, true)]
    public async Task ShootingFinalStartsOnceAndFeedsAfterHeadDownWithoutVacuum(
        bool dryRun, bool withoutFeed = false, bool earlyCompletion = false, bool loseHeadDown = false)
    {
        var settings = new BoltFasteningSettings
        {
            MonitorTorqueCurves = false,
            StopZFeedOnCompletion = !earlyCompletion,
            PickupPreliminaryStartAfterHeadDown = true,
            PickupPreliminaryKeepHeadUp = true,
            ShootingArrivalDelaySeconds = withoutFeed ? 0.3 : 0,
            DryRunMilliseconds = 30,
            SafeZ = 3,
            ShootingHead = new() { FasteningZ = 12 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = earlyCompletion ? 15 : 100 },
        };
        var units = new UnitSettings { ShootingBoltFeeder = !dryRun };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()),
            new() { TimeoutMilliseconds = 500 });
        io.Initialize();
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var shootingBus = new AdcControllerStub { SuppressCompletion = !dryRun && !earlyCompletion };
        using var pickupBus = new AdcControllerStub();
        var shooting = CreateAdcHead(shootingBus, io, FasteningHead.Shooting,
            new(), 1, "Shooting", 115200);
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, new(), 1, "Pickup", 115200);
        var bolt = Bolt(1, FasteningHead.Shooting, 20, 30);
        bolt.FeedDistance = dryRun || withoutFeed ? 0 : 1;
        bolt.FeedSeconds = loseHeadDown ? 1 : 0.15;
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(shooting, pickup, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var headLowered = false;
        var zArrived = false;
        long tubeDetectedAt = 0;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootBolt && on)
            {
                tubeDetectedAt = Stopwatch.GetTimestamp();
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                io.SetInput(InputIo.ShootingTubeBoltDetected, false);
            }
            if (output == OutputIo.ShootingHeadDown && on)
            {
                headLowered = true;
                if (!dryRun)
                {
                    Assert.False(io.GetOutput(OutputIo.ShootBolt));
                    Assert.NotEqual(0, tubeDetectedAt);
                    Assert.InRange(Stopwatch.GetElapsedTime(tubeDetectedAt).TotalSeconds,
                        settings.ShootingArrivalDelaySeconds - 0.02, double.MaxValue);
                }
                Assert.Equal((20d, 30d), (motion.Position.X, motion.Position.Y));
                Assert.True(zArrived);
                Assert.False(motion.IsMoving);
                Assert.Equal(settings.ShootingHead.FasteningZ, motion.Position.Z);
                Assert.False(io.GetInput(InputIo.ShootingHeadVacuumDetected));
                Assert.Equal(!dryRun, io.GetOutput(OutputIo.ShootingBoltStart));
                if (!withoutFeed)
                    io.SetInputs((InputIo.ShootingHeadUp, false), (InputIo.ShootingHeadDown, true));
            }
            if (output == OutputIo.ShootingBoltStart && on)
            {
                Assert.Equal(dryRun, zArrived);
                Assert.False(motion.IsMoving);
                Assert.Equal(dryRun ? settings.ShootingHead.FasteningZ : settings.SafeZ, motion.Position.Z);
                Assert.Equal(dryRun, io.GetInput(InputIo.ShootingHeadDown));
            }
        };
        io.InputChanged += (input, on) =>
        {
            if (input == InputIo.ShootingHeadDown && on && withoutFeed)
                shootingBus.SuppressCompletion = false;
        };
        motion.PositionChanged += (x, y, z) =>
        {
            if (z > settings.ShootingHead.FasteningZ && shootingBus.SuppressCompletion)
            {
                if (loseHeadDown)
                {
                    io.SetInput(InputIo.ShootingHeadDown, false);
                    return;
                }
                Assert.True(io.GetOutput(OutputIo.ShootingBoltStart));
                Assert.True(io.GetInput(InputIo.ShootingHeadDown));
                Assert.False(io.GetInput(InputIo.ShootingHeadVacuumDetected));
                if (z == settings.ShootingHead.FasteningZ + bolt.FeedDistance)
                    shootingBus.SuppressCompletion = false;
            }
            if (zArrived || z != settings.ShootingHead.FasteningZ)
                return;
            zArrived = true;
            Assert.False(io.GetOutput(OutputIo.ShootingHeadDown));
            Assert.Equal(!dryRun, io.GetOutput(OutputIo.ShootingBoltStart));
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = station.RunAsync(stop.Token, selectedBolts: [bolt.Id]);
        if (earlyCompletion)
        {
            await Assert.ThrowsAsync<MotionInterlockException>(() => run);
            var result = Assert.Single(work.GetAssembly(bolt.HeatSink).ShootingBoltResults).Value;
            Assert.False(result.Success);
            Assert.Equal((ushort)AdcEventStatus.FasteningOk, result.Controller?.StatusCode);
            Assert.Equal(0d, result.ZFeedDistance);
            Assert.False(zArrived);
            Assert.False(headLowered);
            Assert.False(motion.IsMoving);
            Assert.False(work.Completed);
        }
        else if (loseHeadDown)
        {
            await Assert.ThrowsAsync<MotionInterlockException>(() => run);
            Assert.False(motion.IsMoving);
            var result = Assert.Single(work.GetAssembly(bolt.HeatSink).ShootingBoltResults).Value;
            Assert.Equal(BoltResultSource.Interrupted, result.Source);
            Assert.True(result.ZFeedDistance > 0 && result.ZFeedDistance < bolt.FeedDistance);
            Assert.False(work.Completed);
        }
        else
        {
            await run;
            Assert.True(headLowered);
            Assert.True(work.Completed);
            var result = Assert.Single(work.GetAssembly(bolt.HeatSink).ShootingBoltResults).Value;
            Assert.Equal(dryRun ? BoltResultSource.DryRun : BoltResultSource.Controller, result.Source);
            Assert.Equal(bolt.FeedDistance, result.ZFeedDistance);
        }
        Assert.Equal(1, shootingBus.StartWrites);
        Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false, 125)]
    public async Task PickupReversesThroughTravelAndStopsBeforePreliminaryStart(
        bool cancel, bool loseBolt = false, bool cancelDuringTravel = false, ushort alarmOnArrival = 0)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            PickupPreliminaryPreset = 3,
            FirstFasteningHead = FasteningHead.Pickup,
            PickupVacuumDelayMilliseconds = 0,
            MonitorTorqueCurves = false,
            SafeZ = 3,
            PickupPosition = new() { X = 100, Y = 100, Z = 5 },
            PickupHead = new() { FasteningZ = 10 },
            Motion = new() { HorizontalSpeed = 1_000, ZSpeed = 20_000 },
        };
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        io.SetInput(InputIo.PickupFeederBoltDetected, true);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var shootingBus = new AdcControllerStub();
        using var pickupBus = new AdcControllerStub();
        SimulatePickupContact(pickupBus, io);
        var shooting = CreateAdcHead(shootingBus, io, FasteningHead.Shooting,
            new(), 1, "Shooting", 115200);
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup,
            new(), 1, "Pickup", 115200);
        var bolt = Bolt(1, FasteningHead.Pickup, 10, 20);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(shooting, pickup, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var aligning = false;
        var rotatedDuringLift = false;
        var rotatedDuringTravel = false;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupHeadVacuumPump)
                io.SetInput(InputIo.PickupHeadVacuumDetected, on);
            if (output == OutputIo.PickupBoltDirection)
            {
                Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
                Assert.False(pickupBus.Running);
            }
            if (output != OutputIo.PickupBoltStart)
                return;
            if (on)
                Assert.Equal(pickupBus.StartWrites == 1, io.GetOutput(OutputIo.PickupBoltDirection));
            if (on && pickupBus.StartWrites == 1)
            {
                Assert.Equal((100d, 100d, settings.PickupPosition.Z), motion.Position);
                Assert.False(motion.IsMoving);
                Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
                Assert.True(io.GetOutput(OutputIo.PickupHeadVacuumPump));
                Assert.True(io.GetOutput(OutputIo.PickupBoltPreset1));
                Assert.True(io.GetOutput(OutputIo.PickupBoltPreset2));
                Assert.False(io.GetOutput(OutputIo.PickupBoltPreset3));
                aligning = true;
                if (!cancel)
                    pickupBus.StopPollsRemaining = 2;
                settings.Motion.ZSpeed = 20;
            }
            else if (!on && aligning)
            {
                aligning = false;
                Assert.True(io.GetOutput(OutputIo.PickupBoltDirection));
                pickupBus.CurrentAlarm = alarmOnArrival;
                settings.Motion.ZSpeed = 20_000;
                if (cancel && !cancelDuringTravel)
                    Assert.InRange(motion.Position.Z, settings.SafeZ, settings.PickupPosition.Z);
                else if (!cancel)
                    Assert.Equal((bolt.FasteningX!.Value, bolt.FasteningY!.Value, settings.SafeZ), motion.Position);
                Assert.False(motion.IsMoving);
                Assert.Empty(work.GetAssembly(HeatSinkSlot.HeatSink1).PickupBoltResults);
            }
            else if (on && station.ActiveStage == BoltFasteningStage.Preliminary)
            {
                Assert.Equal(0, pickupBus.StopPollsRemaining);
                Assert.True(pickupBus.Monitor.Sample?.Status is { Ready: true, Running: false });
                Assert.Equal(settings.SafeZ, motion.Position.Z);
                Assert.Equal(bolt.FasteningX, motion.Position.X);
                Assert.Empty(work.GetAssembly(HeatSinkSlot.HeatSink1).PickupBoltResults);
            }
        };
        motion.PositionChanged += (x, y, z) =>
        {
            if (!aligning)
                return;
            Assert.True(io.GetOutput(OutputIo.PickupBoltDirection));
            if (motion.IsMovingHorizontal)
            {
                rotatedDuringTravel = true;
                Assert.Equal(settings.SafeZ, z);
                Assert.True(io.GetOutput(OutputIo.PickupBoltStart));
                Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
                if (loseBolt)
                    io.SetInput(InputIo.PickupHeadVacuumDetected, false);
                if (cancelDuringTravel)
                    stop.Cancel();
            }
            else if (z < settings.PickupPosition.Z)
            {
                rotatedDuringLift = true;
                Assert.True(io.GetOutput(OutputIo.PickupBoltStart));
                Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
                if (cancel && !cancelDuringTravel)
                    stop.Cancel();
            }
        };
        var run = station.RunAsync(stop.Token, selectedBolts: [bolt.Id]);
        if (alarmOnArrival != 0)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
            Assert.Contains("125", error.Message);
            Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
            Assert.Equal(1, pickupBus.StartWrites);
            Assert.Empty(work.GetAssembly(bolt.HeatSink).PickupBoltResults);
            return;
        }
        if (loseBolt)
        {
            var failure = await Assert.ThrowsAsync<MotionInterlockException>(() => run);
            Assert.Equal(UiText.Get("Pickup vacuum lost before IPM pre-tightening."), failure.Message);
            Assert.True(rotatedDuringTravel);
            Assert.Equal((bolt.FasteningX!.Value, bolt.FasteningY!.Value, settings.SafeZ), motion.Position);
            Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
            Assert.Equal(1, pickupBus.StartWrites);
            Assert.Empty(work.GetAssembly(bolt.HeatSink).PickupBoltResults);
            return;
        }
        await run;
        Assert.True(rotatedDuringLift);
        Assert.Equal(!cancel || cancelDuringTravel, rotatedDuringTravel);
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        if (cancel)
        {
            Assert.Equal(1, pickupBus.StartWrites);
            Assert.Equal(0, shootingBus.StartWrites);
            Assert.Empty(work.GetAssembly(HeatSinkSlot.HeatSink1).PickupBoltResults);
            Assert.False(work.Completed);
            Assert.True(io.GetInput(InputIo.PickupHeadVacuumDetected));
            var resumedFastening = false;
            io.OutputChanged += (output, on) =>
            {
                if (output == OutputIo.PickupBoltStart && on)
                {
                    Assert.Equal((bolt.FasteningX!.Value, bolt.FasteningY!.Value), (motion.Position.X, motion.Position.Y));
                    if (!resumedFastening)
                    {
                        Assert.True(io.GetOutput(OutputIo.PickupHeadVacuumPump));
                        resumedFastening = true;
                    }
                }
                if (output == OutputIo.PickupHeadVacuumPump && !on)
                    Assert.True(resumedFastening);
            };
            using var restart = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await station.RunAsync(restart.Token, selectedBolts: [bolt.Id]);
            Assert.True(resumedFastening);
        }
        Assert.True(work.Completed);
        Assert.Equal(0, shootingBus.StartWrites);
        Assert.Equal(3, pickupBus.StartWrites);
        Assert.False(io.GetOutput(OutputIo.PickupBoltDirection));
        var result = Assert.Single(work.GetAssembly(HeatSinkSlot.HeatSink1).PickupBoltResults).Value;
        Assert.True(result.Success);
        Assert.True(result.PreliminaryResult!.Success);
        Assert.Equal((ushort)2, result.PreliminaryResult.Controller!.EventCount);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, true)]
    public async Task PickupPreliminaryThenFinalFeedsEachBolt(
        bool earlyTorque, bool stopFeedOnCompletion, bool startAfterHeadDown = false, bool keepHeadUp = false)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 14.5,
            PickupPreliminaryStartAfterHeadDown = startAfterHeadDown,
            PickupPreliminaryKeepHeadUp = keepHeadUp,
            FirstFasteningHead = FasteningHead.Pickup,
            PickupPreliminaryPreset = 3,
            PickupFinalPreset = 2,
            ShootingPcbPreset = 2,
            PickupVacuumDelayMilliseconds = 0,
            SafeZ = 3,
            PickupPosition = new() { X = 100, Y = 100, Z = 5 },
            PickupHead = new()
            {
                FasteningZ = 10,
            },
            FeedAccelerationSeconds = 0.05,
            FeedDecelerationSeconds = 0.1,
            StopZFeedOnCompletion = stopFeedOnCompletion,
            Motion = new()
            {
                HorizontalSpeed = 20_000, ZSpeed = 20_000,
                ZAccelerationSeconds = 0.02, ZDecelerationSeconds = 0.03,
            },
        };
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        io.SetInput(InputIo.PickupFeederBoltDetected, true);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var pickupBus = new AdcControllerStub { SuppressCompletion = true };
        using var shootingBus = new AdcControllerStub { SuppressCompletion = true };
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup,
            new(), 1, "Pickup", 115200);
        var shooting = CreateAdcHead(shootingBus, io, FasteningHead.Shooting,
            new(), 1, "Shooting", 115200);
        var bolts = new[]
        {
            new BoltPoint
            {
                Head = FasteningHead.Pickup, X = 10, Y = 20,
                FasteningX = 10, FasteningY = 20,
                FeedDistance = 2, FeedSeconds = 0.12,
                PreliminaryFeedDistance = 3, PreliminaryFeedSeconds = 0.18,
            },
            new BoltPoint
            {
                Head = FasteningHead.Pickup, X = 20, Y = 20,
                FasteningX = 20, FasteningY = 20,
                FeedDistance = 4, FeedSeconds = 0.16,
                PreliminaryFeedDistance = 5, PreliminaryFeedSeconds = 0.2,
            },
        };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var observedMotion = DispatchProxy.Create<IXyMotion, MachineTestSupport.DisplayReadMotion>();
        var motionCalls = (MachineTestSupport.DisplayReadMotion)observedMotion;
        motionCalls.Motion = motion;
        var station = new BoltFasteningStation(shooting, pickup, io, observedMotion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [.. bolts] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var starts = new List<int>();
        var feeds = new List<(int Bolt, double StartZ, double EndZ)>();
        double? feedStartZ = null;
        long feedStartedAt = 0;
        var tableChanges = new List<bool>();
        var pickups = 0;
        var descentCount = 0;
        io.OutputChanged += (output, on) =>
        {
            Assert.NotEqual(OutputIo.ShootingHeadDown, output);
            if (output == OutputIo.PickupHeadVacuumPump)
            {
                io.SetInput(InputIo.PickupHeadVacuumDetected, on);
                if (on)
                {
                    pickups++;
                    Assert.Equal((settings.PickupPosition.X, settings.PickupPosition.Y, settings.PickupPosition.Z), motion.Position);
                    Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
                    Assert.Equal(StationCylinderState.Down, station.PickupTablePosition);
                }
            }
            if (output == OutputIo.PickupTableDown)
                tableChanges.Add(on);
            Assert.False(output == OutputIo.ShootingHeadVacuumPump && on);
            if (!on)
                return;
            Assert.NotEqual(OutputIo.ShootBolt, output);
            Assert.NotEqual(OutputIo.ShootingBoltStart, output);
            if (output == OutputIo.PickupHeadDown)
            {
                descentCount++;
                var preliminary = station.ActiveStage == BoltFasteningStage.Preliminary;
                Assert.Equal(preliminary && !startAfterHeadDown, io.GetOutput(OutputIo.PickupBoltStart));
                if (preliminary)
                {
                    Assert.False(keepHeadUp);
                    Assert.Equal(settings.PickupPreliminaryZ, motion.Position.Z);
                    io.SetInput(InputIo.PickupHeadVacuumDetected, false);
                }
                Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
            }
            if (output == OutputIo.PickupBoltStart)
            {
                if (motion.Position.X == settings.PickupPosition.X
                    && motion.Position.Y == settings.PickupPosition.Y)
                    return;
                var bolt = station.ActiveBolt!;
                var preliminary = station.ActiveStage == BoltFasteningStage.Preliminary;
                var startingBeforeDescent = preliminary && !startAfterHeadDown;
                var headUp = startingBeforeDescent || preliminary && keepHeadUp;
                Assert.Equal(headUp ? StationCylinderState.Up : StationCylinderState.Down, station.PickupHeadPosition);
                Assert.Equal(StationCylinderState.Down, station.PickupTablePosition);
                starts.Add(Array.IndexOf(bolts, bolt) + 1);
                Assert.Equal((bolt.FasteningX!.Value, bolt.FasteningY!.Value), (motion.Position.X, motion.Position.Y));
                pickupBus.SuppressCompletion = true;
                var position = settings.GetBoltPosition(bolt, preliminary);
                Assert.Equal((position.X, position.Y, startingBeforeDescent ? settings.SafeZ : position.Z), motion.Position);
            }
        };
        motion.MovingChanged += moving =>
        {
            if (moving && motion.IsMovingHorizontal && station.ActiveBolt is not null)
            {
                Assert.Equal(settings.SafeZ, motion.Position.Z);
                if (station.ActiveStage == BoltFasteningStage.Preliminary)
                {
                    Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
                    if (pickups > 0)
                    {
                        Assert.True(io.GetOutput(OutputIo.PickupTableDown));
                        Assert.Equal(StationCylinderState.Down, station.PickupTablePosition);
                    }
                }
            }
            if (!io.GetOutput(OutputIo.PickupBoltStart))
                return;
            if (motion.IsMovingHorizontal)
            {
                Assert.Equal(BoltFasteningStage.Preliminary, station.ActiveStage);
                Assert.Equal(settings.SafeZ, motion.Position.Z);
                Assert.True(io.GetOutput(OutputIo.PickupHeadVacuumPump));
                return;
            }
            if (motion.Position.X == settings.PickupPosition.X
                && motion.Position.Y == settings.PickupPosition.Y)
            {
                return;
            }
            if (moving)
            {
                Assert.True(pickupBus.Monitor.Sample!.Status!.Running);
                Assert.Equal(MotionAxis.Z, motionCalls.LastMovedAxis);
                if (station.ActiveStage == BoltFasteningStage.Preliminary && motion.Position.Z == settings.SafeZ)
                {
                    Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
                    return;
                }
                var headUpDuringFeed = station.ActiveStage == BoltFasteningStage.Preliminary && keepHeadUp;
                Assert.Equal(headUpDuringFeed ? StationCylinderState.Up : StationCylinderState.Down, station.PickupHeadPosition);
                Assert.Equal(!headUpDuringFeed, io.GetOutput(OutputIo.PickupHeadDown));
                Assert.Equal(0.02, settings.Motion.ZAccelerationSeconds);
                Assert.Equal(0.03, settings.Motion.ZDecelerationSeconds);
                Assert.Equal(0.05, motionCalls.LastMoveAccelerationSeconds);
                Assert.Equal(0.1, motionCalls.LastMoveDecelerationSeconds);
                var bolt = station.ActiveBolt!;
                var distance = station.ActiveStage == BoltFasteningStage.Preliminary ? bolt.PreliminaryFeedDistance : bolt.FeedDistance;
                var seconds = station.ActiveStage == BoltFasteningStage.Preliminary ? bolt.PreliminaryFeedSeconds : bolt.FeedSeconds;
                var velocity = motionCalls.LastMoveVelocity!.Value;
                var acceleration = velocity / 0.05;
                var deceleration = velocity / 0.1;
                var peakVelocity = Math.Min(velocity, Math.Sqrt(2 * distance / (1 / acceleration + 1 / deceleration)));
                var movingSeconds = distance / peakVelocity + (peakVelocity / acceleration + peakVelocity / deceleration) / 2;
                Assert.Equal(seconds, movingSeconds, 6);
                feedStartZ = motion.Position.Z;
                feedStartedAt = Stopwatch.GetTimestamp();
                if (earlyTorque)
                    pickupBus.SuppressCompletion = false;
            }
            else if (feedStartZ is { } startZ)
            {
                var bolt = station.ActiveBolt!;
                feeds.Add((Array.IndexOf(bolts, bolt) + 1, startZ, motion.Position.Z));
                var distance = station.ActiveStage == BoltFasteningStage.Preliminary ? bolt.PreliminaryFeedDistance : bolt.FeedDistance;
                if (earlyTorque && stopFeedOnCompletion)
                    Assert.InRange(motion.Position.Z, startZ, startZ + distance - 0.01);
                else
                {
                    Assert.Equal(startZ + distance, motion.Position.Z, 3);
                    var seconds = station.ActiveStage == BoltFasteningStage.Preliminary ? bolt.PreliminaryFeedSeconds : bolt.FeedSeconds;
                    Assert.True(Stopwatch.GetElapsedTime(feedStartedAt).TotalSeconds >= seconds - 0.01);
                }
                pickupBus.SuppressCompletion = false;
                feedStartZ = null;
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var results = new List<BoltResult>();
        await station.RunAsync(timeout.Token, selectedBolts: bolts.Select(bolt => bolt.Id).ToArray(),
            resultReceived: (bolt, result) => results.Add(result));
        Assert.True(work.Completed);
        Assert.Equal(new[] { 1, 2, 2, 1 }, starts);
        Assert.Equal(keepHeadUp ? 1 : 2, descentCount);
        Assert.Equal(2, pickups);
        Assert.Equal(new[] { true, false }, tableChanges);
        Assert.Equal(4, feeds.Count);
        Assert.Equal(4, results.Count);
        Assert.All(results, result =>
        {
            var preliminary = result.Stage == BoltFasteningStage.Preliminary;
            Assert.Equal((ushort)(preliminary ? 3 : 2), result.Controller!.Preset);
            Assert.Equal((ushort)(preliminary ? 100 : 80), result.Controller.TorqueCompensationPercent);
        });
        for (var index = 0; index < feeds.Count; index++)
            Assert.Equal(feeds[index].EndZ - feeds[index].StartZ,
                results[index].ZFeedDistance!.Value, 3);
        Assert.All(work.GetAssembly(HeatSinkSlot.HeatSink1).PickupBoltResults.Values, result =>
        {
            Assert.True(result.IsComplete);
            Assert.Equal(FasteningHead.Pickup, result.ToolHead);
            Assert.Equal(FasteningHead.Pickup, result.PreliminaryResult!.ToolHead);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PickupHeadUpOptionChecksTravelAndStopsOnLostUpSensor(bool duringFeed)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryKeepHeadUp = true, PickupPreliminaryStartAfterHeadDown = true,
            PickupPreliminaryZ = 8, SafeZ = 2, MonitorTorqueCurves = false,
            Motion = new() { HorizontalSpeed = 2_000, ZSpeed = 20 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub { SuppressCompletion = true };
        var pickup = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Pickup", 115200);
        var bolt = Bolt(1, FasteningHead.Pickup, 10, 20);
        bolt.PreliminaryFeedDistance = 2;
        bolt.PreliminaryFeedSeconds = 0.5;
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var station = new BoltFasteningStation(pickup, pickup, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PickupTableDown, true);
        if (!duringFeed)
            await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PickupHeadDown, true);
        io.SetInput(InputIo.PickupHeadVacuumDetected, true);

        var injected = false;
        var traveledWithHeadDown = false;
        motion.PositionChanged += (x, y, z) =>
        {
            if (motion.IsMovingHorizontal && station.PickupHeadPosition != StationCylinderState.Up)
                traveledWithHeadDown = true;
            if (injected || x != bolt.FasteningX || y != bolt.FasteningY
                || z <= (duringFeed ? settings.PickupPreliminaryZ : settings.SafeZ) + 0.05)
                return;
            injected = true;
            io.SetInput(InputIo.PickupHeadUp, false);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await Assert.ThrowsAsync<MotionInterlockException>(() => station.RunAsync(timeout.Token, [bolt.Id]));
        Assert.True(injected);
        Assert.False(traveledWithHeadDown);
        Assert.False(motion.IsMoving);
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        Assert.Equal(duringFeed ? 1 : 0, bus.StartWrites);
        var results = work.GetAssembly(bolt.HeatSink).PickupBoltResults;
        if (duringFeed)
        {
            var result = Assert.Single(results).Value;
            Assert.Equal(BoltResultSource.Interrupted, result.Source);
            Assert.InRange(result.ZFeedDistance!.Value, 0.05, bolt.PreliminaryFeedDistance - 0.01);
            await Assert.ThrowsAsync<InvalidOperationException>(() => station.RunAsync(timeout.Token, [bolt.Id]));
            Assert.Equal(1, bus.StartWrites);
        }
        else
        {
            Assert.Empty(results);
            Assert.True(motion.Position.Z < settings.PickupPreliminaryZ);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public async Task PickupPreliminaryTravelStopsWhenHeadOrTableFeedbackIsLost(bool loseTable, bool returningToFeeder = false)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            FirstFasteningHead = FasteningHead.Pickup,
            SafeZ = 3,
            PickupPosition = new() { X = 100, Y = 100, Z = 5 },
            PickupVacuumDelayMilliseconds = 0,
            Motion = new() { HorizontalSpeed = 1_000, ZSpeed = 20_000 },
        };
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        io.SetInput(InputIo.PickupFeederBoltDetected, true);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        SimulatePickupContact(bus, io);
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup,
            new(), 1, "Virtual", 115200);
        var bolts = new[] { Bolt(1, FasteningHead.Pickup, 10, 20), Bolt(2, FasteningHead.Pickup, 20, 20) };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [.. bolts] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var pickups = 0;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupHeadVacuumPump)
            {
                io.SetInput(InputIo.PickupHeadVacuumDetected, on);
                if (on)
                    pickups++;
            }
        };
        var lost = false;
        motion.PositionChanged += (x, y, z) =>
        {
            if (lost || !motion.IsMovingHorizontal)
                return;
            if (returningToFeeder ? pickups != 1 || io.GetOutput(OutputIo.PickupHeadVacuumPump) : pickups != 2)
                return;
            lost = true;
            Assert.Equal(settings.SafeZ, z);
            Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
            Assert.Equal(StationCylinderState.Down, station.PickupTablePosition);
            if (loseTable)
                io.SetInputs((InputIo.PickupTableUp, false), (InputIo.PickupTableDown, false));
            else
                io.SetInputs((InputIo.PickupHeadUp, false), (InputIo.PickupHeadDown, false));
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<MotionInterlockException>(() => station.RunAsync(timeout.Token));
        Assert.True(lost);
        Assert.False(motion.IsMoving);
        Assert.False(motion.IsMovingHorizontal);
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        Assert.Equal(returningToFeeder ? 2 : 3, bus.StartWrites);
        var results = work.GetAssembly(HeatSinkSlot.HeatSink1).PickupBoltResults;
        Assert.Equal(BoltFasteningStage.Preliminary, results[bolts[0].Id].Stage);
        Assert.False(results.ContainsKey(bolts[1].Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdcTorqueMonitoringCompletesCarrierWithoutWritingMdcEnableRegister(bool earlierGraphError)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            PickupVacuumDelayMilliseconds = 0,
            SafeZ = 0, PickupPosition = new() { X = 100, Y = 100, Z = 5 },
            PickupHead = new() { FasteningZ = 10 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
            TorqueCurveSampling = earlierGraphError ? AdcTorqueCurveSampling.Milliseconds10 : AdcTorqueCurveSampling.Milliseconds30,
        };
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        io.SetInput(InputIo.PickupFeederBoltDetected, true);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        var rejection = new AdcResponseException(2, "HComm error 0x02; RX=018602C3A1.");
        using var bus = new AdcControllerStub { RegisterWriteFailure = (4100, 0, rejection) };
        SimulatePickupContact(bus, io);
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var bolt = new BoltPoint { Head = FasteningHead.Pickup, FasteningX = 10, FasteningY = 10 };
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupHeadVacuumPump)
                io.SetInput(InputIo.PickupHeadVacuumDetected, on);
            if (earlierGraphError && output == OutputIo.PickupBoltStart && !on && bus.StartWrites > 0)
                bus.Monitor.ReceiveTorqueCurve(null, "Previous graph block was incomplete.");
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await station.RunAsync(timeout.Token, selectedBolts: [bolt.Id]);
        Assert.True(work.Completed);
        Assert.Equal(3, bus.StartWrites); // Pickup rotation, preliminary and final fastening.
        Assert.Equal(4, bus.RegisterWrites.Count); // Both IPM stages use the same controller.
        Assert.All(bus.RegisterWrites.Chunk(4), writes =>
            Assert.Equal(new (ushort, ushort)[] { (4101, 1), (4102, 4), (4103, (ushort)settings.TorqueCurveSampling), (4104, 1) }, writes));
        Assert.True(bus.GraphRequests >= 2);
        Assert.False(bus.Monitor.IsTorqueCurveMonitoringRequested);
        var result = work.GetAssembly(bolt.HeatSink).PickupBoltResults[bolt.Id];
        Assert.True(result.Success);
        Assert.True(result.IsComplete);
        Assert.NotNull(result.TorqueCurve);
        Assert.Null(result.TorqueCurveError);
        Assert.NotNull(result.PreliminaryResult!.TorqueCurve);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false, 300)]
    [InlineData(true, false, false, 300, true)]
    [InlineData(true, false, false, 0, true)]
    [InlineData(false, false, false, 0, true)]
    public async Task PickupPreliminaryNgUsesFinalVerdictOnlyWhenEnabled(
        bool finalOnly, bool resume, bool finalNg, ushort error = 0, bool keepRunning = false)
    {
        var settings = new BoltFasteningSettings
        {
            PickupFinalResultOnly = finalOnly, PickupPreliminaryZ = 12, SafeZ = 3,
            PickupPreliminaryKeepHeadUp = keepRunning, PickupPreliminaryStartAfterHeadDown = keepRunning,
            PickupHead = new() { FasteningZ = 10 }, MonitorTorqueCurves = false,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub
        {
            ResultStatus = error == 0 ? AdcEventStatus.FasteningNg : AdcEventStatus.Error,
            ResultError = error,
        };
        SimulatePickupContact(bus, io);
        var connection = new HantasSettings { PickupPreliminaryTimeoutMilliseconds = 1_000 };
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, connection, 1, "Pickup", 115200);
        var bolt = Bolt(1, FasteningHead.Pickup, 10, 20);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        io.SetInput(InputIo.PickupHeadVacuumDetected, true);
        if (keepRunning)
        {
            // With the head held up, the drive stays in RUN until alarm 300 or the application's deadline.
            bolt.PreliminaryFeedDistance = 1;
            bolt.PreliminaryFeedSeconds = 0.15;
            motion.PositionChanged += (x, y, z) =>
            {
                if (z >= settings.PickupPreliminaryZ + bolt.PreliminaryFeedDistance)
                    bus.CurrentAlarm = error;
            };
        }
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupHeadVacuumPump && !on)
                io.SetInput(InputIo.PickupHeadVacuumDetected, false);
        };
        var assembly = work.GetAssembly(bolt.HeatSink);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await station.RunAsync(stop.Token, selectedBolts: [bolt.Id], resultReceived: (_, result) =>
        {
            if (result.Stage != BoltFasteningStage.Preliminary)
                return;
            Assert.False(result.Success);
            Assert.Equal(keepRunning, result.Controller is null);
            Assert.Equal(keepRunning || error == 300, result.IsFasteningTimeout);
            Assert.Equal(finalOnly, result.IsPreliminaryNgExcluded);
            Assert.Equal(!finalOnly, result.IsComplete);
            Assert.Equal(finalOnly ? AssemblyResult.Pending : AssemblyResult.Ng, assembly.FasteningResult);
            bus.SuppressCompletion = false;
            bus.ResultError = 0;
            if (keepRunning && error == 0)
                Assert.Contains("timed out after 1000 ms", result.Error);
            bus.ResultStatus = finalNg ? AdcEventStatus.FasteningNg : AdcEventStatus.FasteningOk;
            if (resume)
                stop.Cancel();
        });
        if (resume)
        {
            Assert.False(station.IsFasteningRecorded);
            Assert.Equal("Final tightening pending",
                new FasteningResumeRow(bolt.Id, "IPM 1", bolt.HeatSink, bolt.Head, assembly.PickupBoltResults[bolt.Id]).Status);
            using var restart = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await station.RunAsync(restart.Token, selectedBolts: [bolt.Id]);
        }
        var completed = assembly.PickupBoltResults[bolt.Id];
        Assert.True(work.Completed);
        Assert.True(completed.IsComplete);
        Assert.Equal(finalOnly ? 2 : 1, bus.StartWrites);
        Assert.Equal(finalOnly ? BoltFasteningStage.Final : BoltFasteningStage.Preliminary, completed.Stage);
        Assert.Equal(finalOnly && !finalNg ? AssemblyResult.Ok : AssemblyResult.Ng, assembly.FasteningResult);
        if (finalOnly)
        {
            Assert.False(completed.PreliminaryResult!.Success);
            Assert.Equal(finalNg, completed.IsNg);
        }
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    public async Task AllPickupPreliminaryStagesPrecedeReversePickupFinalsAndResumeWithoutAnotherPickup(
        bool firstNg, bool resume, bool missingCurve, bool pcbFeeding)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            FirstFasteningHead = FasteningHead.Pickup,
            PickupFinalPreset = 2, PickupPreliminaryPreset = 3,
            ShootingPcbPreset = 2,
            ShootingArrivalDelaySeconds = 0,
            TorqueCurveTimeoutMilliseconds = missingCurve ? 50 : 1_000,
            PickupVacuumDelayMilliseconds = 0,
            DryRunMilliseconds = 10,
            SafeZ = 0, PickupPosition = new() { X = 100, Y = 100, Z = 5 },
            PickupHead = new() { FasteningZ = 10 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var units = new UnitSettings { ShootingBoltFeeder = pcbFeeding };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        io.SetInput(InputIo.PickupFeederBoltDetected, true);
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub { SuppressTorqueCurve = missingCurve };
        SimulatePickupContact(bus, io);
        using var shootingBus = new AdcControllerStub { SuppressTorqueCurve = missingCurve };
        shootingBus.TorqueCompensations[2] = 70;
        var log = new ApplicationLog();
        using var factory = log.CreateLoggerFactory();
        bus.BindIo(io, FasteningHead.Pickup);
        shootingBus.BindIo(io, FasteningHead.Shooting);
        var head = new AdcBoltHead(bus, io, FasteningHead.Pickup,
            new(), 1, "Virtual", 115200, factory.CreateLogger<AdcBoltHead>());
        var shootingHead = new AdcBoltHead(shootingBus, io, FasteningHead.Shooting,
            new(), 2, "Virtual", 115200, factory.CreateLogger<AdcBoltHead>());
        var bolts = Enumerable.Range(1, 4).Select(number => new BoltPoint
        {
            Id = BoltId(number), Head = FasteningHead.Pickup,
            HeatSink = number <= 2 ? HeatSinkSlot.HeatSink1 : HeatSinkSlot.HeatSink2,
            FasteningX = number * 10, FasteningY = 10,
        }).ToArray();
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var shootingBolts = Enumerable.Range(1, pcbFeeding ? 4 : 1).Select(number => new BoltPoint
        {
            Head = FasteningHead.Shooting,
            HeatSink = number <= 2 ? HeatSinkSlot.HeatSink1 : HeatSinkSlot.HeatSink2,
            FasteningX = 60 + number * 10, FasteningY = 10, FeedDistance = pcbFeeding ? 1 : 0, FeedSeconds = 0.15,
        }).ToArray();
        var station = new BoltFasteningStation(shootingHead, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [.. shootingBolts, .. bolts] } } },
            units, new BoltFeederUnit(io, new(), units), factory.CreateLogger<BoltFasteningStation>());
        io.SetInputs((InputIo.BoltFasteningHeatSink1Present, true), (InputIo.BoltFasteningHeatSink2Present, true));
        await work.SeatAsync(CancellationToken.None);
        var starts = new List<(int Bolt, ushort Preset)>();
        var pcbStarts = new List<Guid>();
        var headOrder = new List<FasteningHead>();
        var pickups = 0;
        var loweredHeads = 0;
        var tableLowerings = 0;
        var pickupHeadChanges = new List<bool>();
        var expectedCompensationReads = 1;
        motion.PositionChanged += (x, y, z) =>
        {
            if (station.ActiveStage == BoltFasteningStage.Single && z > settings.ShootingHead.FasteningZ)
                shootingBus.SuppressCompletion = false;
        };
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupTableDown && on)
            {
                tableLowerings++;
                if (station.ActiveStage == BoltFasteningStage.Preliminary)
                {
                    Assert.Equal((settings.PickupPosition.X, settings.PickupPosition.Y, settings.SafeZ), motion.Position);
                    Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
                    return;
                }
                Assert.Equal(4, starts.Count);
                var firstFinal = settings.GetBoltPosition(bolts[^1]);
                Assert.Equal((firstFinal.X, firstFinal.Y, settings.SafeZ), motion.Position);
                Assert.False(motion.IsMoving);
                Assert.All(headOrder, head => Assert.Equal(FasteningHead.Pickup, head));
                io.AutoResponseEnabled = false;
                io.SetInputs((InputIo.PickupTableUp, false), (InputIo.PickupTableDown, false));
            }
            if (output == OutputIo.PickupTableDown && !on && tableLowerings > 0
                && station.ActiveStage is not (null or BoltFasteningStage.Preliminary))
            {
                Assert.False(io.GetOutput(OutputIo.PickupHeadDown));
                Assert.False(io.GetInput(InputIo.PickupHeadUp));
                io.AutoResponseEnabled = true;
            }
            if (output == OutputIo.PickupHeadDown && station.ActiveStage is not (null or BoltFasteningStage.Preliminary))
            {
                pickupHeadChanges.Add(on);
                if (on)
                {
                    Assert.True(io.GetOutput(OutputIo.PickupTableDown));
                    Assert.False(io.GetInput(InputIo.PickupTableDown));
                    Assert.Equal(settings.SafeZ, motion.Position.Z);
                    Assert.False(motion.IsMoving);
                    // Both descent outputs must be sent before either feedback is required.
                    io.AutoResponseEnabled = true;
                }
                else
                {
                    io.AutoResponseEnabled = false;
                    io.SetInputs((InputIo.PickupHeadDown, false), (InputIo.PickupHeadUp, false));
                }
            }
            if (output == OutputIo.ShootBolt && on)
            {
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                io.SetInput(InputIo.ShootingHeadVacuumDetected, true);
            }
            if (output is OutputIo.PickupHeadDown or OutputIo.ShootingHeadDown)
            {
                if (on)
                {
                    Assert.Equal(station.ActiveStage == BoltFasteningStage.Preliminary, io.GetOutput(OutputIo.PickupBoltStart));
                    Assert.Equal(pcbFeeding && station.ActiveStage == BoltFasteningStage.Single,
                        io.GetOutput(OutputIo.ShootingBoltStart));
                    loweredHeads++;
                }
            }
            if (output == OutputIo.PickupHeadVacuumPump)
            {
                io.SetInput(InputIo.PickupHeadVacuumDetected, on);
                if (on && station.ActiveStage == BoltFasteningStage.Preliminary)
                    pickups++;
            }
            if (!on || output is not (OutputIo.PickupBoltStart or OutputIo.ShootingBoltStart))
                return;
            if (output == OutputIo.PickupBoltStart
                && motion.Position.X == settings.PickupPosition.X
                && motion.Position.Y == settings.PickupPosition.Y)
                return;
            var tool = output == OutputIo.PickupBoltStart ? FasteningHead.Pickup : FasteningHead.Shooting;
            headOrder.Add(tool);
            var startsDuringApproach = station.ActiveStage == BoltFasteningStage.Preliminary
                || pcbFeeding && station.ActiveStage == BoltFasteningStage.Single;
            Assert.Equal(startsDuringApproach ? StationCylinderState.Up : StationCylinderState.Down,
                tool == FasteningHead.Pickup ? station.PickupHeadPosition : station.ShootingHeadPosition);
            Assert.Equal(tool == FasteningHead.Pickup ? StationCylinderState.Down : StationCylinderState.Up, station.PickupTablePosition);
            if (station.ActiveBolt!.Head == FasteningHead.Shooting)
            {
                shootingBus.SuppressCompletion = pcbFeeding;
                pcbStarts.Add(station.ActiveBolt.Id);
                Assert.True(io.GetOutput(OutputIo.ShootingBoltPreset2));
                Assert.False(io.GetOutput(OutputIo.ShootingBoltPreset3));
                return;
            }
            var preset = station.ActiveStage == BoltFasteningStage.Preliminary ? settings.PickupPreliminaryPreset : settings.PickupFinalPreset;
            var controller = tool == FasteningHead.Pickup ? bus : shootingBus;
            starts.Add((Array.IndexOf(bolts, station.ActiveBolt) + 1, preset));
            controller.ResultStatus = firstNg && starts.Count == 1 ? AdcEventStatus.FasteningNg : AdcEventStatus.FasteningOk;
            Assert.Equal(expectedCompensationReads * 2,
                controller.CompensationReads);
            bus.TorqueCompensations[2] = 85;
            bus.TorqueCompensations[3] = 95;
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        BoltResult? beforeStop = null;
        if (resume)
        {
            await station.RunAsync(stop.Token, resultReceived: (bolt, result) =>
            {
                if (bolt.Id == bolts[^1].Id && result.Stage == BoltFasteningStage.Preliminary)
                    stop.Cancel();
            });
            Assert.False(work.Completed);
            Assert.Equal(4, starts.Count);
            Assert.Single(log.Snapshot(), entry => entry.Message.Contains(": preset selection,"));
            Assert.All(starts, item => Assert.Equal((ushort)3, item.Preset));
            beforeStop = work.GetAssembly(HeatSinkSlot.HeatSink1).PickupBoltResults[bolts[0].Id];
            Assert.Equal(BoltFasteningStage.Preliminary, beforeStop.Stage);
            Assert.False(beforeStop.IsComplete);
            Assert.Equal((ushort)100, beforeStop.Controller!.TorqueCompensationPercent);
            Assert.False(station.IsFasteningRecorded);
            Assert.Equal("Final tightening pending",
                new FasteningResumeRow(bolts[0].Id, "Bolt", HeatSinkSlot.HeatSink1, bolts[0].Head, beforeStop).Status);
        }
        if (resume)
            expectedCompensationReads++;
        var shootingGraphWritesBeforeResume = shootingBus.RegisterWrites.Count;
        var shootingGraphRequestsBeforeResume = shootingBus.GraphRequests;
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var remaining = resume ? bolts.Where(bolt => work.GetAssembly(bolt.HeatSink).PickupBoltResults
            .GetValueOrDefault(bolt.Id) is not { IsComplete: true }).Select(bolt => bolt.Id)
            .Concat(shootingBolts.Select(bolt => bolt.Id)).ToArray() : null;
        var run = station.RunAsync(finish.Token, selectedBolts: remaining, resultReceived: (bolt, result) =>
        {
            if (bolt.Head == FasteningHead.Shooting)
            {
                if (pcbFeeding)
                {
                    Assert.Equal((ushort)2, result.Controller!.Preset);
                    Assert.Equal((ushort)70, result.Controller.TorqueCompensationPercent);
                    Assert.True(result.Success);
                }
                else
                    Assert.Null(result.Controller);
            }
            else
            {
                var expected = result.Controller!.Preset == 2 ? (resume ? 85 : 80) : (resume ? 95 : 100);
                Assert.Equal((ushort)expected, result.Controller.TorqueCompensationPercent);
                Assert.Equal(1, result.Torque);
                if (result.Stage == BoltFasteningStage.Final)
                    Assert.Equal(settings.SafeZ, motion.Position.Z);
            }
        });
        try
        {
            Assert.True(await WaitUntilAsync(() => work.Completed || run.IsCompleted, TimeSpan.FromSeconds(20)));
            Assert.True(work.Completed, run.Exception?.ToString() ?? station.NextStep.ToString());
            Assert.Equal(3, log.Snapshot().Count(entry => entry.Message.Contains(": preset selection,")));
            Assert.Equal(expectedCompensationReads * 2, bus.CompensationReads);
            Assert.Equal(pcbFeeding ? expectedCompensationReads : 0, shootingBus.CompensationReads);
            if (resume)
            {
                if (!pcbFeeding)
                {
                    Assert.Equal(shootingGraphWritesBeforeResume, shootingBus.RegisterWrites.Count);
                    Assert.Equal(shootingGraphRequestsBeforeResume, shootingBus.GraphRequests);
                }
            }
            (int, ushort)[] expected = [(1, 3), (2, 3), (3, 3), (4, 3), (4, 2), (3, 2), (2, 2), (1, 2)];
            if (firstNg)
                expected = expected.Where(item => item != (1, (ushort)2)).ToArray();
            Assert.Equal(expected, starts);
            Assert.Equal(shootingBolts.Select(bolt => bolt.Id), pcbStarts);
            if (pcbFeeding)
                Assert.Equal(shootingBolts.Length, log.Snapshot().Count(entry =>
                    entry.Message.Contains("using shooting supply started during previous retraction.")));
            Assert.Equal(expected.Select(item => FasteningHead.Pickup)
                .Concat(shootingBolts.Select(bolt => bolt.Head)), headOrder);
            Assert.Equal(4, pickups);
            Assert.Equal(resume ? 2 : 1, tableLowerings);
            var stageResults = bolts.SelectMany(bolt => new PcbBoltResultView(bolt.Id, null, bolt.Head,
                work.GetAssembly(bolt.HeatSink).PickupBoltResults[bolt.Id], null, settings).StageResults).ToArray();
            Assert.Equal(expected.Length, stageResults.Length);
            Assert.All(stageResults.Where(row => row.Result.ToolHead == FasteningHead.Pickup), row =>
            {
                if (missingCurve)
                {
                    Assert.Null(row.Result.TorqueCurve);
                    Assert.NotNull(row.Result.TorqueCurveError);
                }
                else
                {
                    Assert.NotNull(row.Result.TorqueCurve);
                    Assert.Null(row.Result.TorqueCurveError);
                    Assert.Equal(row.Result.Controller!.ScrewCount, row.Result.TorqueCurve.ScrewCount);
                }
            });
            Assert.False(head.Monitor.IsTorqueCurveMonitoringRequested);
            Assert.True(station.IsFasteningRecorded);
            foreach (var bolt in bolts)
            {
                var result = work.GetAssembly(bolt.HeatSink).PickupBoltResults[bolt.Id];
                Assert.True(result.IsComplete);
                if (firstNg && bolt.Id == bolts[0].Id)
                {
                    Assert.False(result.Success);
                    Assert.Equal(BoltFasteningStage.Preliminary, result.Stage);
                    Assert.Equal(AssemblyResult.Ng, work.GetAssembly(bolt.HeatSink).FasteningResult);
                }
                else
                {
                    Assert.Equal(BoltFasteningStage.Final, result.Stage);
                    var preliminary = result.PreliminaryResult;
                    Assert.Equal((ushort)3, preliminary!.Controller!.Preset);
                    Assert.Equal((ushort)2, result.Controller!.Preset);
                    Assert.Equal(FasteningHead.Pickup, result.ToolHead);
                    Assert.Equal(FasteningHead.Pickup, preliminary.ToolHead);
                }
            }
            Assert.Equal((resume ? 5 : 4) + shootingBolts.Length, loweredHeads);
            Assert.Equal(resume ? new[] { true, false } : [false], pickupHeadChanges);
        }
        finally
        {
            finish.Cancel();
            await run;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PickupFinalFeedbackLossPreservesPreliminary(bool duringRun, bool loseShootingHead)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            FirstFasteningHead = FasteningHead.Pickup, PickupFinalPreset = 3,
            SafeZ = 3, PickupHead = new() { FasteningZ = 10 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var pickupBus = new AdcControllerStub { SuppressCompletion = true };
        using var shootingBus = new AdcControllerStub { SuppressCompletion = true };
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, new(), 1, "Pickup", 115200);
        var shooting = CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new(), 1, "Shooting", 115200);
        var bolt = new BoltPoint
        {
            Head = FasteningHead.Pickup, FasteningX = 10, FasteningY = 10,
        };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(shooting, pickup, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            new(), new BoltFeederUnit(io, new(), new()));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        var preliminary = assembly.RecordBolt(FasteningHead.Pickup, bolt.Id, new(true, 1) { Stage = BoltFasteningStage.Preliminary });
        var lostInput = loseShootingHead ? InputIo.ShootingHeadUp : InputIo.PickupTableDown;
        if (duringRun)
        {
            io.OutputChanged += (output, on) =>
            {
                if (output == OutputIo.PickupBoltStart && on)
                    io.SetInput(lostInput, false);
            };
        }
        else
        {
            motion.PositionChanged += (x, y, z) =>
            {
                if (x == bolt.FasteningX && y == bolt.FasteningY && z > settings.SafeZ)
                    io.SetInput(lostInput, false);
            };
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<MotionInterlockException>(() => station.RunAsync(timeout.Token, selectedBolts: [bolt.Id]));
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        Assert.Equal(duringRun ? 1 : 0, pickupBus.StartWrites);
        Assert.Equal(0, shootingBus.StartWrites);
        var result = assembly.PickupBoltResults[bolt.Id];
        if (duringRun)
        {
            Assert.Equal(BoltResultSource.Interrupted, result.Source);
            Assert.Same(preliminary, result.PreliminaryResult);
        }
        else
            Assert.Same(preliminary, result);
        Assert.False(work.Completed);
    }

    [Theory]
    [InlineData(930, 335, 9d, true, true)]
    [InlineData(880, 335, null, true, true)]
    [InlineData(779, 335, 9d, true, false)]
    [InlineData(930, 335, 9d, false, false)]
    [InlineData(930, 300, 9d, true, false)]
    public async Task TorqueOptionAcceptsOnly335AtOrAboveTargetAndKeepsControllerData(
        ushort measured, ushort error, double? maximum, bool enabled, bool expectedOk)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12, SafeZ = 3, PickupPreliminaryStartAfterHeadDown = true,
            AcceptTorqueError335AtOrAboveTarget = enabled,
            PickupHead = new() { FasteningZ = 10 }, MonitorTorqueCurves = false, IpmRetighteningCount = 2,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        bus.ResultReplies.Enqueue(AdcFasteningResult.FromRegisters(
            [1, 250, 2, 200, 200, 1000, 0, 0, 0, 1, enabled ? (ushort)335 : (ushort)0, 0,
                (ushort)(enabled ? AdcEventStatus.FasteningNg : AdcEventStatus.FasteningOk), 0]));
        bus.ResultReplies.Enqueue(AdcFasteningResult.FromRegisters(
            [2, 250, 1, 780, 780, 1000, 0, 0, 0, 2, 0, 0, (ushort)AdcEventStatus.FasteningOk, 0]));
        bus.ResultReplies.Enqueue(AdcFasteningResult.FromRegisters(
            [3, 250, 3, 780, measured, 1000, 0, 0, 0, 3, error, 0, (ushort)AdcEventStatus.Error, 0]));
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, new() { StatusPollMilliseconds = 20 }, 1, "Pickup", 115200);
        var bolt = Bolt(1, FasteningHead.Pickup, 10, 20);
        bolt.PreliminaryMaximumTorque = 1.8;
        bolt.MaximumTorque = maximum;
        var work = CreateFasteningBackup(io);
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        io.SetInput(InputIo.PickupHeadVacuumDetected, true);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupHeadVacuumPump && !on)
                io.SetInput(InputIo.PickupHeadVacuumDetected, false);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await station.RunAsync(timeout.Token, selectedBolts: [bolt.Id]);
        Assert.True(work.Completed);
        Assert.Equal(3, bus.StartWrites);
        var assembly = work.GetAssembly(bolt.HeatSink);
        var result = assembly.PickupBoltResults[bolt.Id];
        Assert.True(result.PreliminaryResult!.Success);
        Assert.Equal(1.6, result.PreliminaryResult.CompensatedTorque);
        Assert.Equal(expectedOk, result.Success);
        Assert.Equal(expectedOk ? AssemblyResult.Ok : AssemblyResult.Ng, assembly.FasteningResult);
        Assert.DoesNotContain("MaximumTorque", System.Text.Json.JsonSerializer.Serialize(result));
        Assert.Equal(measured / 100.0, result.Torque);
        Assert.Equal(error, result.Controller!.ErrorCode);
        Assert.Equal((ushort)AdcEventStatus.Error, result.Controller.StatusCode);
        Assert.Equal(measured, result.Controller.Registers![4]);
    }

    [Theory]
    [InlineData(1, 2, 3)]
    [InlineData(1, 2, 3, false, false, 0.125, 0.55)]
    [InlineData(1, 1, 3, false, false, 0d)]
    [InlineData(0, 1, 1)]
    [InlineData(1, 1, 3, true)]
    [InlineData(1, 1, 3, false, true)]
    public async Task LastIpmOnEachPcbLiftsBeforeStartAndFeedsToTheOriginalTargetDuringRun(
        double distance, int extraRuns, ushort repeatPreset, bool stopOnLift = false, bool stopOnDescent = false,
        double? offset = null, double? repeatSeconds = null)
    {
        var settings = new BoltFasteningSettings
        {
            IpmRetighteningCount = extraRuns, PickupRetighteningPreset = repeatPreset,
            FeedAccelerationSeconds = 0.05, FeedDecelerationSeconds = 0.05,
            PickupHead = new() { FasteningZ = 10 }, SafeZ = 3,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        var observed = DispatchProxy.Create<IXyMotion, MachineTestSupport.DisplayReadMotion>();
        var moves = (MachineTestSupport.DisplayReadMotion)observed;
        moves.Motion = motion;
        using var bus = new AdcControllerStub();
        bus.TorqueCompensations[3] = 95;
        var head = new AdcBoltHead(bus, io, FasteningHead.Pickup, new() { StatusPollMilliseconds = 10 }, 1, "Pickup", 115200);
        var bolts = Enumerable.Range(1, 4).Select(number => new BoltPoint
        {
            Id = BoltId(number), Head = FasteningHead.Pickup,
            HeatSink = number <= 2 ? HeatSinkSlot.HeatSink1 : HeatSinkSlot.HeatSink2,
            FasteningX = number * 10, FasteningY = 20, FeedDistance = distance, FeedSeconds = 0.25,
            RetighteningZOffset = offset, RetighteningFeedSeconds = repeatSeconds,
        }).ToArray();
        var work = CreateFasteningBackup(io);
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var station = new BoltFasteningStation(head, head, io, observed, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [.. bolts] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInputs((InputIo.BoltFasteningHeatSink1Present, true), (InputIo.BoltFasteningHeatSink2Present, true));
        await work.SeatAsync(CancellationToken.None);
        var preliminaries = new Dictionary<Guid, BoltResult>();
        foreach (var bolt in bolts)
            preliminaries[bolt.Id] = work.GetAssembly(bolt.HeatSink).RecordBolt(bolt.Head, bolt.Id,
                new(true, 1) { Stage = BoltFasteningStage.Preliminary });

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var starts = new List<int>();
        var presetChanges = new List<(OutputIo Output, bool On)>();
        var changes = new List<OutputIo>();
        var targetZ = 10 + distance;
        var stoppedZ = 10d;
        var startZ = 10d;
        var seconds = 0.25;
        motion.PositionChanged += (x, y, z) =>
        {
            if (io.GetOutput(OutputIo.PickupBoltStart))
            {
                // Bolt 3 finishes early on both its first run and the repeat.
                if (stopOnDescent && starts.Count == 3 && z >= startZ + 0.2)
                    stop.Cancel();
                else if (z >= (starts.Count is 2 or 3 ? startZ + 0.2 : targetZ))
                    bus.SuppressCompletion = false;
                return;
            }
            if (stopOnLift && starts.Count == 2 && moves.AxisMoves.Count == 1 && z < 11)
                stop.Cancel();
        };
        io.OutputChanged += (output, on) =>
        {
            if (output is OutputIo.PickupBoltPreset1 or OutputIo.PickupBoltPreset2 or OutputIo.PickupBoltPreset3)
            {
                Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
                presetChanges.Add((output, on));
                return;
            }
            if (output != OutputIo.PickupBoltStart)
            {
                changes.Add(output);
                return;
            }
            if (!on)
            {
                // Small feedback differences still require a lift (bolt 3) or a feed (bolt 1).
                if (distance == 0 && starts.Count is 2 or 5)
                    motion.SetAxisPosition(MotionAxis.Z, starts.Count == 2 ? 10.001 : 9.999, homed: true);
                stoppedZ = motion.Position.Z;
                if (targetZ > startZ)
                {
                    Assert.Equal((MotionAxis.Z, targetZ), Assert.Single(moves.AxisMoves));
                    Assert.Equal((targetZ - startZ) / (seconds - 0.05), moves.LastMoveVelocity!.Value, 8);
                    if (starts.Count is 2 or 3)
                        Assert.InRange(stoppedZ, startZ + 0.2, targetZ - 0.01);
                }
                else
                    Assert.Empty(moves.AxisMoves);
                moves.AxisMoves.Clear();
                changes.Clear();
                return;
            }

            var number = Array.IndexOf(bolts, station.ActiveBolt) + 1;
            var repeat = starts.LastOrDefault() == number;
            startZ = repeat ? Math.Min(stoppedZ, 10d) : 10d;
            if (repeat && offset.HasValue)
                startZ = stoppedZ - offset.Value;
            seconds = repeat ? repeatSeconds ?? 0.25 : 0.25;
            Assert.Equal(repeat ? repeatPreset : settings.PickupFinalPreset, head.Monitor.Sample!.Status!.Preset);
            Assert.True(io.GetOutput(OutputIo.PickupBoltPreset1));
            Assert.Equal(repeat && repeatPreset == 3, io.GetOutput(OutputIo.PickupBoltPreset2));
            Assert.False(io.GetOutput(OutputIo.PickupBoltPreset3));
            Assert.Equal((number * 10d, 20d, startZ), motion.Position);
            Assert.False(motion.IsMoving);
            Assert.True(io.GetOutput(OutputIo.PickupHeadDown));
            Assert.True(io.GetOutput(OutputIo.PickupTableDown));
            if (repeat)
            {
                Assert.Empty(changes);
                if (startZ < stoppedZ)
                    Assert.Equal((MotionAxis.Z, startZ), Assert.Single(moves.AxisMoves));
                else
                    Assert.Empty(moves.AxisMoves);
            }
            moves.AxisMoves.Clear();
            starts.Add(number);
            bus.SuppressCompletion = targetZ > startZ;
            bus.ResultStatus = repeat && number == 3 ? AdcEventStatus.FasteningNg : AdcEventStatus.FasteningOk;
        };
        // Configure each simulated cycle before the controller sees its START edge.
        bus.BindIo(io, FasteningHead.Pickup);
        await station.RunAsync(stop.Token, selectedBolts: bolts.Select(bolt => bolt.Id).ToArray());
        Assert.Equal(repeatPreset == 3 ? 3 : 2, bus.CompensationReads);
        if (stopOnLift || stopOnDescent)
        {
            Assert.Equal(stopOnLift
                ? new[] { (OutputIo.PickupBoltPreset1, true) }
                : new[] { (OutputIo.PickupBoltPreset1, true), (OutputIo.PickupBoltPreset2, true) }, presetChanges);
            Assert.Equal(stopOnLift ? new[] { 4, 3 } : new[] { 4, 3, 3 }, starts);
            Assert.False(work.Completed);
            Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
            var interrupted = work.GetAssembly(HeatSinkSlot.HeatSink2).PickupBoltResults[bolts[2].Id];
            Assert.Equal(BoltResultSource.Interrupted, interrupted.Source);
            if (stopOnLift)
                Assert.Null(interrupted.ZFeedDistance);
            else
                Assert.InRange(interrupted.ZFeedDistance!.Value, 0.19, 0.99);
            return;
        }
        Assert.True(work.Completed, $"START order [{string.Join(", ", starts)}], results read {bus.ResultReads}");
        Assert.Equal(new[] { 4, 3, 3, 2, 1 }.Concat(Enumerable.Repeat(1, extraRuns)), starts);
        Assert.Equal(repeatPreset == 3
            ? new[] { (OutputIo.PickupBoltPreset1, true), (OutputIo.PickupBoltPreset2, true),
                (OutputIo.PickupBoltPreset2, false), (OutputIo.PickupBoltPreset2, true) }
            : new[] { (OutputIo.PickupBoltPreset1, true) }, presetChanges);
        Assert.Equal(1 + bolts.Length, bus.GraphRequests); // Monitoring setup plus one graph per bolt.
        foreach (var number in new[] { 1, 3 })
        {
            var bolt = bolts[number - 1];
            var result = work.GetAssembly(bolt.HeatSink).PickupBoltResults[bolt.Id];
            Assert.Same(preliminaries[bolt.Id], result.PreliminaryResult);
            Assert.Equal(bolt.Id, result.BoltId);
            Assert.Null(result.PreviousFinalResult);
            Assert.Equal(number == 1, result.Success);
            Assert.Equal(BoltFasteningStage.Final, result.Stage);
            Assert.Equal(starts.LastIndexOf(number) + 1, result.Controller!.EventCount);
            Assert.Equal(repeatPreset, result.Controller.Preset);
            Assert.Equal(bus.TorqueCompensations[repeatPreset], result.Controller.TorqueCompensationPercent);
            Assert.Equal(result.Controller.ScrewCount, result.TorqueCurve!.ScrewCount);
            if (number == 3 && distance > 0)
                Assert.InRange(result.ZFeedDistance!.Value, 0.19, 0.99);
            else
                Assert.Equal(number == 1 ? targetZ - startZ : 0, result.ZFeedDistance);
        }
    }

    [Fact]
    public async Task ResumedPickupFinalChecksOutputAndWaitsForBothInputsAfterXy()
    {
        var settings = new BoltFasteningSettings
        {
            SafeZ = 3, PickupHead = new() { FasteningZ = 10 }, DryRunMilliseconds = 30,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var bolt = Bolt(1, FasteningHead.Pickup, 10, 20);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var units = new UnitSettings { PickupBoltFeeder = false, ShootingBoltFeeder = false };
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.RecordBolt(bolt.Head, bolt.Id, new BoltResult(true, 1) { Stage = BoltFasteningStage.Preliminary });

        // Table already down with its output OFF; head still up with its down output ON.
        io.AutoResponseEnabled = false;
        io.SetInputs((InputIo.PickupTableUp, false), (InputIo.PickupTableDown, true));
        io.SetOutput(OutputIo.PickupHeadDown, true);
        var tableCommand = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupTableDown && on)
            {
                Assert.Equal((bolt.FasteningX!.Value, bolt.FasteningY!.Value, settings.SafeZ), motion.Position);
                Assert.False(motion.IsMoving);
                tableCommand.TrySetResult();
            }
            if (output == OutputIo.PickupBoltStart && on)
            {
                Assert.Equal(StationCylinderState.Down, station.PickupHeadPosition);
                Assert.Equal(StationCylinderState.Down, station.PickupTablePosition);
                started = true;
            }
        };
        motion.PositionChanged += (x, y, z) =>
        {
            if (!started && x == bolt.FasteningX && y == bolt.FasteningY && z > settings.SafeZ)
                Assert.Equal(StationCylinderState.Down, station.PickupHeadPosition);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = station.RunAsync(timeout.Token, selectedBolts: [bolt.Id]);
        await tableCommand.Task.WaitAsync(timeout.Token);
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        io.AutoResponseEnabled = true;
        await run;
        Assert.True(started);
        Assert.True(work.Completed);
        Assert.Equal(BoltFasteningStage.Final, assembly.PickupBoltResults[bolt.Id].Stage);
    }

    [Theory]
    [InlineData(InputIo.PickupHeadUp, true)]
    [InlineData(InputIo.PickupTableUp, true)]
    [InlineData(InputIo.PickupHeadDown, false)]
    [InlineData(InputIo.PickupTableDown, false)]
    public async Task PickupFinalTravelStopsWhenHeadOrTableFeedbackIsLost(InputIo lostInput, bool firstBolt)
    {
        var settings = new BoltFasteningSettings
        {
            FirstFasteningHead = FasteningHead.Pickup,
            SafeZ = 3,
            DryRunMilliseconds = 30,
            PickupHead = new() { FasteningZ = 10 },
            Motion = new() { HorizontalSpeed = 100, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        var pickup = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Pickup", 115200);
        var bolts = new[] { Bolt(1, FasteningHead.Pickup, 10, 20), Bolt(2, FasteningHead.Pickup, 20, 30) };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var units = new UnitSettings { PickupBoltFeeder = false, ShootingBoltFeeder = false };
        var station = new BoltFasteningStation(pickup, pickup, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [.. bolts] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        foreach (var bolt in bolts)
            assembly.RecordBolt(FasteningHead.Pickup, bolt.Id, new(true, 1) { Stage = BoltFasteningStage.Preliminary });
        var target = firstBolt ? bolts[1] : bolts[0];
        var preliminary = assembly.PickupBoltResults[target.Id];
        var expectedPosition = firstBolt ? StationCylinderState.Up : StationCylinderState.Down;
        var lost = false;
        motion.PositionChanged += (x, y, z) =>
        {
            if (lost || !motion.IsMovingHorizontal || station.ActiveBolt?.Id != target.Id)
                return;
            Assert.Equal(settings.SafeZ, z);
            Assert.Equal(expectedPosition, station.PickupHeadPosition);
            Assert.Equal(expectedPosition, station.PickupTablePosition);
            Assert.True(station.IsHorizontalMoveAllowed);
            lost = true;
            io.SetInput(lostInput, false);
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<MotionInterlockException>(() => station.RunAsync(stop.Token, selectedBolts: [bolts[0].Id, bolts[1].Id]));
        Assert.True(lost);
        Assert.False(motion.IsMoving);
        Assert.Equal(firstBolt ? 0 : 1, bus.StartWrites);
        Assert.Same(preliminary, assembly.PickupBoltResults[target.Id]);
        io.SetInput(lostInput, true);
        Assert.Equal(firstBolt, station.IsHorizontalMoveAllowed);
    }

    [Fact]
    public async Task FinalResumeKeepsHeldBoltUntilOperatorRemovesIt()
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            FirstFasteningHead = FasteningHead.Pickup,
            PickupPreliminaryPreset = 3,
            SafeZ = 0, PickupPosition = new() { X = 100, Y = 100, Z = 5 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()),
            new() { TimeoutMilliseconds = 1_000 });
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var bolt = new BoltPoint { Head = FasteningHead.Pickup, FasteningX = 10, FasteningY = 10 };
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        var preliminary = assembly.RecordBolt(FasteningHead.Pickup, bolt.Id, new(true, 1) { Stage = BoltFasteningStage.Preliminary });
        io.SetOutput(OutputIo.PickupHeadVacuumPump, true);
        io.SetInput(InputIo.PickupHeadVacuumDetected, true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failure = await Assert.ThrowsAsync<MotionInterlockException>(() => station.RunAsync(stop.Token, [bolt.Id]));
        Assert.Equal(UiText.Get("Remove the bolt from the pickup head before starting."), failure.Message);
        Assert.Equal(0, bus.StartWrites);
        Assert.True(io.GetOutput(OutputIo.PickupHeadVacuumPump));
        Assert.Same(preliminary, assembly.PickupBoltResults[bolt.Id]);
        Assert.False(work.Completed);

        io.SetOutput(OutputIo.PickupHeadVacuumPump, false);
        io.SetInput(InputIo.PickupHeadVacuumDetected, false);
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await station.RunAsync(finish.Token, selectedBolts: [bolt.Id]);
        var result = assembly.PickupBoltResults[bolt.Id];
        Assert.Equal(BoltFasteningStage.Final, result.Stage);
        Assert.Same(preliminary, result.PreliminaryResult);
        Assert.True(result.Success);
        Assert.True(work.Completed);
        Assert.Equal(1, bus.StartWrites);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrCanceledRunCompensationReadCannotStartFastening(bool cancel)
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new System.IO.IOException("Compensation read failed.");
        using var bus = new AdcControllerStub
        {
            CompensationReadFailure = cancel ? null : failure,
            CompensationReadBarrier = cancel ? barrier.Task : null,
        };
        var settings = new BoltFasteningSettings { PickupPreliminaryZ = 12, FirstFasteningHead = FasteningHead.Pickup };
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var bolt = new BoltPoint { Head = FasteningHead.Pickup, FasteningX = 10, FasteningY = 10 };
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var run = station.RunAsync(stop.Token);
        if (cancel)
        {
            Assert.True(await WaitUntilAsync(() => bus.CompensationReads == 1, TimeSpan.FromSeconds(2)));
            stop.Cancel();
            await run;
        }
        else
            Assert.Same(failure, await Assert.ThrowsAsync<System.IO.IOException>(() => run));
        Assert.Equal(1, bus.CompensationReads);
        Assert.Equal(0, bus.StartWrites);
        Assert.Equal(0, bus.EventReads);
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        Assert.Empty(work.Assemblies);
    }

    [Fact]
    public async Task PickupStageSettingsAndCombinedTurnsSurviveStorage()
    {
        // Old mode switches are ignored, and no longer appear when settings are saved.
        var settings = System.Text.Json.JsonSerializer.Deserialize<BoltFasteningSettings>(
            """{"PickupFasteningMode":0,"PickupFirstBoltRetighteningEnabled":false,"IpmRetighteningEnabled":true,"PickupFinalHeadCycleEnabled":true,"HeadDownDelayMilliseconds":5000}""")!;
        var savedSettings = System.Text.Json.JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("PickupFasteningMode", savedSettings);
        Assert.DoesNotContain("PickupFirstBoltRetighteningEnabled", savedSettings);
        Assert.DoesNotContain("PickupFinalHeadCycleEnabled", savedSettings);
        Assert.DoesNotContain("HeadDownDelayMilliseconds", savedSettings);
        Assert.Equal(FasteningHead.Shooting, settings.FirstFasteningHead);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.FirstFasteningHead = (FasteningHead)99);
        settings.FirstFasteningHead = FasteningHead.Pickup;
        Assert.Equal((ushort)2, settings.PickupPreliminaryPreset);
        Assert.Equal((ushort)1, settings.ShootingPcbPreset);
        var previous = System.Text.Json.JsonSerializer.Deserialize<BoltFasteningSettings>("""{"PickupFinalPreset":2}""")!;
        Assert.Equal((ushort)2, previous.PickupPreliminaryPreset);
        Assert.Equal((ushort)3, previous.PickupRetighteningPreset);
        Assert.Equal((ushort)1, previous.ShootingPcbPreset);
        Assert.DoesNotContain("IpmRetighteningEnabled", savedSettings);
        Assert.Equal(0, settings.IpmRetighteningCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.IpmRetighteningCount = -1);
        settings.IpmRetighteningCount = 2;
        Assert.True(settings.MonitorTorqueCurves);
        Assert.Equal(AdcTorqueCurveSampling.Milliseconds30, settings.TorqueCurveSampling);
        Assert.Equal(1_000, settings.TorqueCurveTimeoutMilliseconds);
        Assert.Equal(3_000, settings.TorqueCurveStopTimeoutMilliseconds);
        Assert.Equal(0, settings.PickupPreliminaryStartDelayMilliseconds);
        Assert.False(settings.PickupPreliminaryStartAfterHeadDown);
        Assert.Equal(0, settings.PickupFinalStartDelayMilliseconds);
        Assert.Equal(0, settings.ShootingPcbStartDelayMilliseconds);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.PickupPreliminaryStartDelayMilliseconds = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.PickupFinalStartDelayMilliseconds = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.ShootingPcbStartDelayMilliseconds = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.PickupFinalPreset = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.PickupRetighteningPreset = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.PickupRetighteningPreset = 4);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.PickupPreliminaryPreset = 4);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.ShootingPcbPreset = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.ShootingPcbPreset = 4);
        settings.PickupFinalPreset = 1;
        settings.PickupPreliminaryPreset = 3;
        settings.PickupRetighteningPreset = 2;
        settings.ShootingPcbPreset = 2;
        settings.MonitorTorqueCurves = false;
        settings.TorqueCurveSampling = AdcTorqueCurveSampling.Milliseconds15;
        settings.TorqueCurveTimeoutMilliseconds = 2_000;
        settings.TorqueCurveStopTimeoutMilliseconds = 5_000;
        settings.PickupPreliminaryStartDelayMilliseconds = 125;
        settings.PickupPreliminaryStartAfterHeadDown = true;
        settings.PickupFinalStartDelayMilliseconds = 250;
        settings.ShootingPcbStartDelayMilliseconds = 375;
        var store = OpenMachineStore();
        await store.SaveSettingsAsync([settings]);
        var loaded = (await MachineSettings.LoadAsync(store)).BoltFastening;
        Assert.Equal(FasteningHead.Pickup, loaded.FirstFasteningHead);
        Assert.Equal(settings.PickupFinalPreset, loaded.PickupFinalPreset);
        Assert.Equal(settings.PickupRetighteningPreset, loaded.PickupRetighteningPreset);
        Assert.Equal(2, loaded.IpmRetighteningCount);
        Assert.Equal(settings.PickupPreliminaryPreset, loaded.PickupPreliminaryPreset);
        Assert.Equal(settings.ShootingPcbPreset, loaded.ShootingPcbPreset);
        Assert.False(loaded.MonitorTorqueCurves);
        Assert.Equal(AdcTorqueCurveSampling.Milliseconds15, loaded.TorqueCurveSampling);
        Assert.Equal(2_000, loaded.TorqueCurveTimeoutMilliseconds);
        Assert.Equal(5_000, loaded.TorqueCurveStopTimeoutMilliseconds);
        Assert.Equal(125, loaded.PickupPreliminaryStartDelayMilliseconds);
        Assert.True(loaded.PickupPreliminaryStartAfterHeadDown);
        Assert.Equal(250, loaded.PickupFinalStartDelayMilliseconds);
        Assert.Equal(375, loaded.ShootingPcbStartDelayMilliseconds);
        settings.FirstFasteningHead = FasteningHead.Shooting;
        await store.SaveSettingsAsync([settings]);
        loaded = (await MachineSettings.LoadAsync(store)).BoltFastening;
        Assert.Equal(FasteningHead.Shooting, loaded.FirstFasteningHead);
        Assert.Equal((ushort)3, loaded.PickupPreliminaryPreset);
        var preliminary = new BoltResult(true, 2)
        {
            Stage = BoltFasteningStage.Preliminary,
            Controller = new("Virtual", 1, 1, 100, 1, 2, 100, 0, 0, 3600, 1, 0, 0, 1, 0, null)
            {
                TorqueCompensationPercent = 80,
            },
        };
        var final = preliminary with
        {
            Stage = BoltFasteningStage.Final, PreliminaryResult = preliminary,
            Controller = preliminary.Controller with { Preset = 3, Angle3 = 720, TorqueCompensationPercent = 100 },
        };
        var restored = System.Text.Json.JsonSerializer.Deserialize<BoltResult>(System.Text.Json.JsonSerializer.Serialize(final))!;
        Assert.Equal(10, restored.PreliminaryResult!.MeasuredTurns);
        Assert.Equal((ushort)80, restored.PreliminaryResult.Controller!.TorqueCompensationPercent);
        Assert.Equal((ushort)100, restored.Controller!.TorqueCompensationPercent);
        Assert.Equal(2, restored.MeasuredTurns);
        Assert.Equal(12, restored.TotalTurns);
        Assert.Null((restored with { PreliminaryResult = preliminary with { Controller = null } }).TotalTurns);

        var firstFinal = restored with { Stage = BoltFasteningStage.FinalBeforeRetightening };
        Assert.False((preliminary with { Source = BoltResultSource.DryRun }).IsComplete);
        Assert.True(firstFinal.IsComplete);
        Assert.False((firstFinal with { Source = BoltResultSource.Interrupted }).IsComplete);
        Assert.True((firstFinal with { Success = false }).IsComplete);
        var assembly = new HeatSinkAssembly(HeatSinkSlot.HeatSink1);
        var boltId = Guid.NewGuid();
        assembly.RecordBolt(FasteningHead.Pickup, boltId, preliminary);
        assembly.RecordBolt(FasteningHead.Pickup, boltId, firstFinal);
        var retightened = restored with
        {
            Stage = BoltFasteningStage.Retightening, PreliminaryResult = null, PreviousFinalResult = firstFinal,
            Controller = restored.Controller! with { Angle3 = 360 },
        };
        retightened = System.Text.Json.JsonSerializer.Deserialize<BoltResult>(System.Text.Json.JsonSerializer.Serialize(retightened))!;
        Assert.True(retightened.IsComplete);
        Assert.Equal(13, retightened.TotalTurns);
        Assert.Equal(12, retightened.PreviousFinalResult!.TotalTurns);
        assembly.RecordBolt(FasteningHead.Pickup, boltId, retightened);
        assembly.CompleteFastening();
        assembly.CompleteInspection();
        Assert.Equal(AssemblyResult.Ok, assembly.Result);
    }

    [Fact]
    public async Task UnsupportedBoltHeadDoesNotCompleteTheCarrierWithoutFastening()
    {
        var settings = new BoltFasteningSettings { SafeZ = 0 };
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new VirtualAdcBus();
        var head = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        var bolt = new BoltPoint { Head = (FasteningHead)123, FasteningX = 0, FasteningY = 0 };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            new() { ShootingBoltFeeder = false, PickupBoltFeeder = false },
            new BoltFeederUnit(io, new(), new() { ShootingBoltFeeder = false, PickupBoltFeeder = false }));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        work.Changed += () =>
        {
            if (work.Completed)
                stop.Cancel();
        };
        var started = false;
        io.OutputChanged += (output, on) =>
        {
            if (on && output is OutputIo.ShootingBoltStart or OutputIo.PickupBoltStart)
                started = true;
        };

        var failure = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => station.RunAsync(stop.Token));

        Assert.Equal(bolt.Head, failure.ActualValue);
        Assert.False(started);
        Assert.False(work.Completed);
        Assert.Empty(work.Assemblies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveFasteningDoesNotRecheckBackupHeight(bool selectedTest)
    {
        var settings = new BoltFasteningSettings
        {
            MonitorTorqueCurves = false,
            DryRunMilliseconds = 20,
            SafeZ = 0,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new VirtualAdcBus();
        var head = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        var bolts = new[] { Bolt(1, FasteningHead.Shooting, 0, 0), Bolt(2, FasteningHead.Shooting, 0, 0) };
        var work = CreateFasteningBackup(io, seated: false);
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new())
            {
                Current = { Pcb = new() { BoltPoints = [.. bolts], FasteningOrder = [.. bolts.Select(bolt => bolt.Id)] } },
            }, units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        Assert.Equal(BoltFasteningState.Waiting, station.NextStep);
        await work.SeatAsync(default);
        var backupMotion = (VirtualMotionService)work.Motion!.Feedback;
        var starts = 0;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootingBoltStart && on)
            {
                starts++;
                if (starts == 1)
                    backupMotion.SetAxisPosition(MotionAxis.Z, 4.8, homed: true);
            }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        work.Changed += () =>
        {
            if (work.Completed)
                stop.Cancel();
        };

        await station.RunAsync(stop.Token, selectedBolts: selectedTest ? bolts.Select(bolt => bolt.Id).ToArray() : null);

        Assert.Equal(2, starts);
        Assert.False(work.CarrierSeated);
        Assert.True(work.Completed);
        Assert.Equal(2, work.GetAssembly(HeatSinkSlot.HeatSink1).ShootingBoltResults.Count);
        Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
    }

    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, false, true)]
    public async Task PcbPresenceChangeStopsFasteningWithoutRestarting(
        bool selectedTest, bool betweenBolts, bool otherPcbPresent, bool secondPcbArrives)
    {
        var settings = new BoltFasteningSettings
        {
            SafeZ = 0,
            DryRunMilliseconds = 20,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new VirtualAdcBus();
        var head = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        var bolt = Bolt(1, FasteningHead.Shooting, 0, 0);
        var otherBolt = Bolt(2, FasteningHead.Shooting, 0, 0);
        otherBolt.HeatSink = HeatSinkSlot.HeatSink2;
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new())
            {
                Current = { Pcb = new() { BoltPoints = [bolt, otherBolt], FasteningOrder = [bolt.Id, otherBolt.Id] } },
            },
            new() { ShootingBoltFeeder = false },
            new BoltFeederUnit(io, new(), new() { ShootingBoltFeeder = false }));
        io.SetInputs((InputIo.BoltFasteningHeatSink1Present, true),
            (InputIo.BoltFasteningHeatSink2Present, otherPcbPresent));
        await work.SeatAsync(CancellationToken.None);
        var job = work.CurrentJob;
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        var started = false;
        var starts = 0;
        var lowered = false;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootingBoltStart && on)
            {
                started = true;
                starts++;
                if (!betweenBolts)
                    io.SetInput(secondPcbArrives ? InputIo.BoltFasteningHeatSink2Present
                        : InputIo.BoltFasteningHeatSink1Present, secondPcbArrives);
            }
            if (output == OutputIo.ShootingHeadDown && on)
                lowered = true;
        };
        station.Changed += () =>
        {
            if (betweenBolts && started && station.ActiveBolt == (otherPcbPresent ? otherBolt : null))
                io.SetInput(InputIo.BoltFasteningHeatSink1Present, false);
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var failure = await Record.ExceptionAsync(
            () => station.RunAsync(stop.Token, selectedBolts: selectedTest ? [bolt.Id] : null));
        Assert.True(failure is MotionInterlockException,
            $"Failure={failure}, starts={starts}, step={station.Step}, HS1={io.GetInput(InputIo.BoltFasteningHeatSink1Present)}, results={assembly.ShootingBoltResults.Count}");
        Assert.True(started);
        Assert.Equal(1, starts);
        Assert.True(lowered);
        Assert.Equal(otherPcbPresent || secondPcbArrives, work.CarrierSeated);
        Assert.Same(job, work.CurrentJob);
        Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
        var result = Assert.Single(assembly.ShootingBoltResults).Value;
        Assert.Equal(betweenBolts ? BoltResultSource.DryRun : BoltResultSource.Interrupted, result.Source);
        Assert.False(work.Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PickupVacuumWaitRequiresCurrentFeedback(bool on)
    {
        var settings = new BoltFasteningSettings();
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings()), new() { TimeoutMilliseconds = 100 })
        { AutoResponseEnabled = false };
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var station = CreateFastening(head, head, io, motion, settings);
        io.SetInput(InputIo.PickupHeadVacuumDetected, !on);
        var scheduler = new ConcurrentExclusiveSchedulerPair();
        try
        {
            await Task.Factory.StartNew(async () =>
            {
                var waiting = station.SetVacuumAsync(FasteningHead.Pickup, on, CancellationToken.None);
                io.SetInput(InputIo.PickupHeadVacuumDetected, on);
                io.SetInput(InputIo.PickupHeadVacuumDetected, !on);
                await Assert.ThrowsAsync<IoTimeoutException>(() => waiting);

                io.SetInput(InputIo.PickupHeadVacuumDetected, on);
                await station.SetVacuumAsync(FasteningHead.Pickup, on, CancellationToken.None);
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
    public async Task MeasuredResultSurvivesStopClearanceAndStorageFailures(bool failClearance, bool failStop)
    {
        var settings = new BoltFasteningSettings
        {
            SafeZ = 5,
            ShootingArrivalDelaySeconds = 0,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        settings.ShootingHead.FasteningZ = 12;
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub { SuppressCompletion = true };
        using var pickupBus = new VirtualAdcBus();
        var shooting = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var units = new UnitSettings();
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var recipes = new RecipeManager(OpenMachineStore(), new())
        {
            Current = { Pcb = new() { BoltPoints = [Bolt(1, FasteningHead.Shooting, 20, 30)] } },
        };
        var station = new BoltFasteningStation(shooting, pickup, io, motion, new MotionStatus(motion), settings,
            work, recipes, units,
            new BoltFeederUnit(io, new(), units));
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        var clearFailure = new IOException("Head rise failed.");
        var storageFailure = new IOException("Result storage failed.");
        var stopFailure = new IOException("START OFF failed.");
        var headWasLowered = false;
        io.InputChanged += (input, on) =>
        {
            if (input == InputIo.ShootingHeadDown && on)
                bus.SuppressCompletion = false;
        };
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootBolt && on)
            {
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                io.SetInput(InputIo.ShootingHeadVacuumDetected, true);
            }
            if (output == OutputIo.ShootingHeadDown)
            {
                if (on)
                {
                    headWasLowered = true;
                    if (failStop)
                        bus.StopWriteFailure = stopFailure;
                }
                else if (headWasLowered && failClearance)
                    throw clearFailure;
            }
        };
        assembly.ResultsChanged += updated =>
        {
            if (!updated.ShootingBoltResults.ContainsKey(VirtualTestSupport.BoltId(1)))
                return;
            Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
            Assert.False(bus.Running);
            if (!failClearance && !failStop)
            {
                Assert.Equal(StationCylinderState.Up, station.ShootingHeadPosition);
                Assert.Equal(0, motion.Position.Z);
            }
            throw storageFailure;
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (failClearance || failStop)
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => station.RunAsync(stop.Token));
            Assert.Equal(new Exception[] { failStop ? stopFailure : clearFailure, storageFailure }, failure.InnerExceptions);
        }
        else
        {
            Assert.Same(storageFailure, await Assert.ThrowsAsync<IOException>(() => station.RunAsync(stop.Token)));
        }
        Assert.True(assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Success);
        Assert.NotNull(assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Torque);
        Assert.NotNull(assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Controller);
        Assert.Equal(1, bus.StartWrites);
        Assert.False(work.Completed);
    }

    public enum CurveRetractionScenario { Delayed, Timeout, Stop, RetractionFailure, GraphFailure, BothFailures }

    [Theory]
    [InlineData(CurveRetractionScenario.Delayed)]
    [InlineData(CurveRetractionScenario.Timeout)]
    [InlineData(CurveRetractionScenario.Stop)]
    [InlineData(CurveRetractionScenario.RetractionFailure)]
    [InlineData(CurveRetractionScenario.GraphFailure)]
    [InlineData(CurveRetractionScenario.BothFailures)]
    public async Task TorqueCurveReceptionOverlapsRetractionAndKeepsEachBoltResult(CurveRetractionScenario scenario)
    {
        var settings = new BoltFasteningSettings
        {
            SafeZ = 5,
            ShootingArrivalDelaySeconds = 0,
            ShootingHead = new() { FasteningZ = 12 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
            TorqueCurveTimeoutMilliseconds = scenario == CurveRetractionScenario.Timeout ? 100 : 3_000,
        };
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub
        {
            SuppressTorqueCurve = true,
            ResultStatus = scenario == CurveRetractionScenario.Timeout ? AdcEventStatus.FasteningNg : AdcEventStatus.FasteningOk,
        };
        using var pickupBus = new AdcControllerStub();
        var shooting = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Shooting", 115200);
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, new(), 1, "Pickup", 115200);
        var bolts = new[] { Bolt(1, FasteningHead.Shooting, 20, 30), Bolt(2, FasteningHead.Shooting, 40, 50) };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var units = new UnitSettings();
        var station = new BoltFasteningStation(shooting, pickup, io, motion, new(motion), settings,
            work, new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [.. bolts] } } },
            units, new BoltFeederUnit(io, new(), units));
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var results = work.GetAssembly(HeatSinkSlot.HeatSink1).ShootingBoltResults;
        var retractionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retractionFailure = new IOException("Retraction failed while receiving the graph.");
        var graphFailure = new IOException("Graph request failed.");
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootBolt && on)
            {
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                io.SetInput(InputIo.ShootingHeadVacuumDetected, true);
            }
            if (output == OutputIo.ShootingBoltStart && bus.StartWrites == 1)
            {
                if (on && scenario is CurveRetractionScenario.GraphFailure or CurveRetractionScenario.BothFailures)
                    bus.GraphRequestFailure = graphFailure;
                if (!on && scenario == CurveRetractionScenario.BothFailures)
                    settings.Motion.ZSpeed = 10;
            }
            if (output == OutputIo.ShootingHeadDown && !on && bus.ResultReads == 1)
            {
                Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
                Assert.Empty(results);
                retractionStarted.TrySetResult();
                if (scenario == CurveRetractionScenario.RetractionFailure)
                    throw retractionFailure;
            }
        };
        motion.PositionChanged += (x, y, z) =>
        {
            if (scenario == CurveRetractionScenario.BothFailures
                && retractionStarted.Task.IsCompleted && bus.GraphRequests >= 2)
                throw retractionFailure;
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var run = station.RunAsync(stop.Token, selectedBolts: bolts.Select(bolt => bolt.Id).ToArray());
        try
        {
            await retractionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            switch (scenario)
            {
                case CurveRetractionScenario.Delayed:
                    Assert.True(await WaitUntilAsync(() => !motion.IsMoving
                        && station.ShootingHeadPosition == StationCylinderState.Up && bus.GraphRequests >= 2,
                        TimeSpan.FromSeconds(2)));
                    Assert.Equal(settings.SafeZ, motion.Position.Z);
                    Assert.Equal(1, bus.StartWrites);
                    Assert.Empty(results);
                    bus.SuppressTorqueCurve = false;
                    await bus.RequestTorqueCurveAsync(1);
                    await run.WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.True(work.Completed);
                    Assert.Equal(2, bus.StartWrites);
                    Assert.Equal((ushort)1, results[bolts[0].Id].TorqueCurve!.ScrewCount);
                    Assert.Equal((ushort)2, results[bolts[1].Id].TorqueCurve!.ScrewCount);
                    break;
                case CurveRetractionScenario.Timeout:
                    await run.WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.True(work.Completed);
                    Assert.Equal(2, bus.StartWrites);
                    Assert.All(results.Values, result =>
                    {
                        Assert.False(result.Success);
                        Assert.Null(result.TorqueCurve);
                        Assert.NotNull(result.TorqueCurveError);
                    });
                    break;
                case CurveRetractionScenario.Stop:
                    stop.Cancel();
                    await run.WaitAsync(TimeSpan.FromSeconds(1));
                    break;
                case CurveRetractionScenario.RetractionFailure:
                    Assert.Same(retractionFailure, await Assert.ThrowsAsync<IOException>(
                        () => run.WaitAsync(TimeSpan.FromSeconds(1))));
                    break;
                case CurveRetractionScenario.GraphFailure:
                    Assert.Same(graphFailure, await Assert.ThrowsAsync<IOException>(
                        () => run.WaitAsync(TimeSpan.FromSeconds(2))));
                    Assert.Equal(settings.SafeZ, motion.Position.Z);
                    Assert.Equal(StationCylinderState.Up, station.ShootingHeadPosition);
                    break;
                case CurveRetractionScenario.BothFailures:
                    var failures = (await Assert.ThrowsAsync<AggregateException>(
                        () => run.WaitAsync(TimeSpan.FromSeconds(2)))).Flatten().InnerExceptions;
                    Assert.Contains(retractionFailure, failures);
                    Assert.Contains(graphFailure, failures);
                    break;
            }
            Assert.False(motion.IsMoving);
            Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
            Assert.NotNull(results[bolts[0].Id].Controller);
            if (scenario != CurveRetractionScenario.Timeout)
                Assert.True(results[bolts[0].Id].Success);
            if (scenario is not CurveRetractionScenario.Delayed and not CurveRetractionScenario.Timeout)
            {
                Assert.Equal(1, bus.StartWrites);
                Assert.Single(results);
                Assert.False(work.Completed);
            }
        }
        finally
        {
            stop.Cancel();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResultTimeoutRecordsNgRaisesHeadAndContinuesToNextBolt(bool noRun)
    {
        var settings = new BoltFasteningSettings
        {
            SafeZ = 5,
            ShootingArrivalDelaySeconds = 0,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        settings.ShootingHead.FasteningZ = 12;
        var controllerSettings = new IoBoltHardwareSettings();
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings(), controllerSettings), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var pickupBus = new VirtualAdcBus();
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        using var bus = new AdcControllerStub { SuppressCompletion = true };
        if (noRun)
            bus.RunReplies.Enqueue(false);
        IBoltHead head = CreateAdcHead(bus, io, FasteningHead.Shooting,
            new HantasSettings { FasteningTimeoutMilliseconds = 1_000 }, 1, "Virtual", 115200);
        var units = new UnitSettings();
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        Assert.Null(work.LastCycleSeconds);
        var layout = new PcbLayout
        {
            BoltPoints = [Bolt(1, FasteningHead.Shooting, 20, 30), Bolt(2, FasteningHead.Shooting, 30, 40)],
        };
        var station = new BoltFasteningStation(head, pickup, io, motion, new MotionStatus(motion), settings,
            work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = layout } }, units,
            new BoltFeederUnit(io, new(), units));
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        var raisedAfterTimeout = false;
        var loweredOnFirstBolt = false;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootingHeadDown && on && bus.StartWrites == 1)
                loweredOnFirstBolt = true;
            if (output == OutputIo.ShootBolt && on)
            {
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                io.SetInput(InputIo.ShootingHeadVacuumDetected, true);
            }
        };
        // START precedes descent. Only the second bolt finishes after the head reaches the work.
        io.InputChanged += (input, on) =>
        {
            if (input == InputIo.ShootingHeadDown && on && bus.StartWrites == 2)
                bus.SuppressCompletion = false;
        };
        assembly.ResultsChanged += updated =>
        {
            if (!raisedAfterTimeout && updated.ShootingBoltResults.ContainsKey(VirtualTestSupport.BoltId(1)))
            {
                Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
                Assert.False(bus.Running);
                Assert.Equal(StationCylinderState.Up, station.ShootingHeadPosition);
                Assert.Equal(settings.SafeZ, motion.Position.Z);
                raisedAfterTimeout = true;
            }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var run = station.RunAsync(stop.Token);
        try
        {
            Assert.True(await WaitUntilAsync(() => work.Completed || run.IsCompleted, TimeSpan.FromSeconds(7)));
            Assert.True(work.Completed, run.Exception?.ToString());
            Assert.True(work.LastCycleSeconds > 0);
            Assert.True(raisedAfterTimeout);
            Assert.Equal(2, bus.StartWrites);
            var failed = assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)];
            Assert.False(failed.Success);
            Assert.True(failed.IsFasteningTimeout);
            Assert.Equal(!noRun, loweredOnFirstBolt);
            Assert.Null(failed.Torque);
            Assert.Null(failed.Controller);
            Assert.Contains("timed out after 1000 ms", failed.Error);
            Assert.NotNull(failed.RecordedAt);
            Assert.True(assembly.ShootingBoltResults[VirtualTestSupport.BoltId(2)].Success);
            Assert.Equal(AssemblyResult.Ng, assembly.FasteningResult);
            Assert.Equal(StationCylinderState.Up, station.ShootingHeadPosition);
            Assert.Equal(0, motion.Position.Z);
        }
        finally
        {
            stop.Cancel();
            await run;
        }
    }

    public enum RetractionScenario { HeadFirst, ZFirst, Stop, MotionFailure, HeadAndMotionFailure }

    [Theory]
    [InlineData(FasteningHead.Pickup, RetractionScenario.HeadFirst)]
    [InlineData(FasteningHead.Shooting, RetractionScenario.ZFirst)]
    [InlineData(FasteningHead.Pickup, RetractionScenario.Stop)]
    [InlineData(FasteningHead.Shooting, RetractionScenario.MotionFailure)]
    [InlineData(FasteningHead.Shooting, RetractionScenario.HeadAndMotionFailure)]
    [InlineData(FasteningHead.Shooting, RetractionScenario.ZFirst, true)]
    [InlineData(FasteningHead.Shooting, RetractionScenario.Stop, true)]
    public async Task RetractionOverlapsHeadAndZAndDrainsBothBeforeNextBolt(
        FasteningHead selectedHead, RetractionScenario scenario, bool pickupNext = false)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            FirstFasteningHead = selectedHead,
            SafeZ = 5,
            DryRunMilliseconds = 20,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        settings.PickupHead.FasteningZ = 12;
        settings.ShootingHead.FasteningZ = 12;
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()),
            new() { TimeoutMilliseconds = 3_000 });
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub { SuppressCompletion = true };
        using var otherBus = new AdcControllerStub { SuppressCompletion = true };
        var head = CreateAdcHead(bus, io, selectedHead, new(), 1, "Virtual", 115200);
        var otherHead = CreateAdcHead(otherBus, io,
            selectedHead == FasteningHead.Pickup ? FasteningHead.Shooting : FasteningHead.Pickup,
            new(), 1, "Other", 115200);
        var nextHead = pickupNext ? FasteningHead.Pickup : FasteningHead.Shooting;
        var retractionZ = settings.SafeZ;
        var bolts = new[] { Bolt(1, selectedHead, 20, 30), Bolt(2, nextHead, 40, 50) };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(
            selectedHead == FasteningHead.Shooting ? head : otherHead,
            selectedHead == FasteningHead.Pickup ? head : otherHead,
            io, motion, new(motion), settings,
            work, new RecipeManager(OpenMachineStore(), new())
            {
                Current = { Pcb = new()
                {
                    BoltPoints = [.. bolts],
                    FasteningOrder = selectedHead == FasteningHead.Pickup ? [bolts[1].Id, bolts[0].Id] : [],
                } },
            },
            new() { ShootingBoltFeeder = false, PickupBoltFeeder = false },
            new BoltFeederUnit(io, new(), new() { ShootingBoltFeeder = false, PickupBoltFeeder = false }));
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        foreach (var bolt in bolts.Where(bolt => bolt.Head == FasteningHead.Pickup))
            assembly.RecordBolt(bolt.Head, bolt.Id, new(true, 1) { Stage = BoltFasteningStage.Preliminary });
        await ((IIoService)io).SetOutputAndWaitAsync(
            OutputIo.PickupTableDown, selectedHead == FasteningHead.Pickup);
        var firstPosition = settings.GetBoltPosition(bolts[0]);
        await station.MoveToXYAsync(firstPosition.X, firstPosition.Y);
        await station.MoveZAsync(firstPosition.Z);
        var (start, down, vacuum, upInput, downInput) = selectedHead == FasteningHead.Pickup
            ? (OutputIo.PickupBoltStart, OutputIo.PickupHeadDown, OutputIo.PickupHeadVacuumPump,
                InputIo.PickupHeadUp, InputIo.PickupHeadDown)
            : (OutputIo.ShootingBoltStart, OutputIo.ShootingHeadDown, OutputIo.ShootingHeadVacuumPump,
                InputIo.ShootingHeadUp, InputIo.ShootingHeadDown);
        var fasteningStarted = false;
        var riseRequested = false;
        var vacuumReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextXy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var motionFailure = new IOException("Retraction Z failed.");
        var headFailure = new IOException("Head UP failed.");
        var failMotion = false;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        io.OutputChanged += (output, on) =>
        {
            if (output == start && on)
            {
                fasteningStarted = true;
                io.SetOutput(vacuum, true);
                if (selectedHead == FasteningHead.Pickup)
                    io.SetInput(InputIo.PickupHeadVacuumDetected, true);
            }
            if (output == down && on)
            {
                io.AutoResponseEnabled = false;
                io.SetInputs((upInput, false), (downInput, true));
            }
            if (output == OutputIo.PickupTableDown)
            {
                if (fasteningStarted && on)
                {
                    Assert.True(io.GetInput(upInput));
                    Assert.False(motion.IsMoving);
                    Assert.Equal(settings.SafeZ, motion.Position.Z);
                }
                else if (fasteningStarted)
                {
                    Assert.True(riseRequested);
                    Assert.False(io.GetOutput(OutputIo.PickupHeadDown));
                    Assert.True(motion.IsMoving);
                }
                io.SetInputs((InputIo.PickupTableUp, !on), (InputIo.PickupTableDown, on));
            }
            if (output == (selectedHead == FasteningHead.Pickup ? OutputIo.ShootingHeadDown : OutputIo.PickupHeadDown))
            {
                var otherUp = selectedHead == FasteningHead.Pickup ? InputIo.ShootingHeadUp : InputIo.PickupHeadUp;
                var otherDown = selectedHead == FasteningHead.Pickup ? InputIo.ShootingHeadDown : InputIo.PickupHeadDown;
                io.SetInputs((otherUp, !on), (otherDown, on));
            }
            if (!fasteningStarted)
                return;
            if (output == start && !on)
                settings.Motion.ZSpeed = 10; // Hold Z in motion while cylinder feedback is controlled independently.
            if (output == vacuum && !on)
            {
                Assert.False(io.GetOutput(start));
                vacuumReleased.TrySetResult();
            }
            if (output == down && !on)
            {
                Assert.False(io.GetOutput(start));
                Assert.False(io.GetOutput(vacuum));
                riseRequested = true;
                if (scenario == RetractionScenario.HeadAndMotionFailure)
                {
                    // The head command fails first; draining the cancelled Z move also fails.
                    failMotion = true;
                    throw headFailure;
                }
            }
        };
        motion.PositionChanged += (x, y, z) =>
        {
            if (failMotion)
                throw motionFailure;
            if (!fasteningStarted || x == 20 && y == 30)
                return;
            Assert.True(io.GetInput(upInput));
            Assert.Equal(retractionZ, z);
            nextXy.TrySetResult();
            stop.Cancel();
        };
        var results = selectedHead == FasteningHead.Pickup ? assembly.PickupBoltResults : assembly.ShootingBoltResults;
        var run = station.RunAsync(stop.Token, selectedBolts: bolts.Select(bolt => bolt.Id).ToArray());
        try
        {
            await vacuumReleased.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (selectedHead == FasteningHead.Pickup)
            {
                Assert.False(riseRequested);
                Assert.False(motion.IsMoving);
                Assert.Equal(12, motion.Position.Z);
                io.SetInput(InputIo.PickupHeadVacuumDetected, false);
            }
            if (scenario != RetractionScenario.HeadAndMotionFailure)
            {
                Assert.True(await WaitUntilAsync(() => riseRequested && motion.IsMoving, TimeSpan.FromSeconds(1)));
                Assert.False(io.GetInput(upInput));
                Assert.DoesNotContain(results.Values, result => result.Stage != BoltFasteningStage.Preliminary);
                Assert.False(nextXy.Task.IsCompleted);
            }
            switch (scenario)
            {
                case RetractionScenario.HeadFirst:
                    io.SetInputs((upInput, true), (downInput, false));
                    Assert.True(motion.IsMoving);
                    Assert.False(nextXy.Task.IsCompleted);
                    await nextXy.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    await run;
                    break;
                case RetractionScenario.ZFirst:
                    Assert.True(await WaitUntilAsync(() => !motion.IsMoving, TimeSpan.FromSeconds(2)));
                    Assert.Equal(retractionZ, motion.Position.Z);
                    Assert.False(nextXy.Task.IsCompleted);
                    Assert.DoesNotContain(results.Values, result => result.Stage != BoltFasteningStage.Preliminary);
                    io.SetInputs((upInput, true), (downInput, false));
                    await nextXy.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    await run;
                    break;
                case RetractionScenario.Stop:
                    stop.Cancel();
                    await run.WaitAsync(TimeSpan.FromSeconds(1));
                    Assert.False(nextXy.Task.IsCompleted);
                    break;
                case RetractionScenario.MotionFailure:
                    failMotion = true;
                    Assert.Same(motionFailure, await Assert.ThrowsAsync<IOException>(
                        () => run.WaitAsync(TimeSpan.FromSeconds(1))));
                    Assert.False(nextXy.Task.IsCompleted);
                    break;
                case RetractionScenario.HeadAndMotionFailure:
                    var failures = (await Assert.ThrowsAsync<AggregateException>(
                        () => run.WaitAsync(TimeSpan.FromSeconds(1)))).Flatten().InnerExceptions;
                    Assert.Equal(2, failures.Count);
                    Assert.Contains(headFailure, failures);
                    Assert.Contains(motionFailure, failures);
                    Assert.False(nextXy.Task.IsCompleted);
                    break;
            }
            Assert.False(motion.IsMoving);
            Assert.False(io.GetOutput(start));
            Assert.Equal(1, bus.StartWrites);
            Assert.True(results[bolts[0].Id].Success);
            Assert.Equal(BoltResultSource.DryRun, results[bolts[0].Id].Source);
            Assert.Equal(selectedHead, results[bolts[0].Id].ToolHead);
        }
        finally
        {
            stop.Cancel();
            await run.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IpmFinalSuppliesFirstPcbDuringRetractionAndLastBoltReturnsDirectlyToZero(bool stopDuringSupply)
    {
        var settings = new BoltFasteningSettings
        {
            FirstFasteningHead = FasteningHead.Pickup,
            SafeZ = 5,
            DryRunMilliseconds = 20,
            ShootingArrivalDelaySeconds = 0,
            MonitorTorqueCurves = false,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        settings.PickupHead.FasteningZ = 12;
        settings.ShootingHead.FasteningZ = 12;
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var pickupBus = new AdcControllerStub();
        using var shootingBus = new AdcControllerStub();
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, new(), 1, "Pickup", 115200);
        var shooting = CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new(), 1, "Shooting", 115200);
        var bolts = new[] { Bolt(1, FasteningHead.Pickup, 20, 30), Bolt(2, FasteningHead.Shooting, 40, 50) };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var units = new UnitSettings { PickupBoltFeeder = false };
        var station = new BoltFasteningStation(shooting, pickup, io, motion, new(motion), settings,
            work, new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [.. bolts] } } },
            units, new BoltFeederUnit(io, new(), units));
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.RecordBolt(FasteningHead.Pickup, bolts[0].Id,
            new(true, 1) { Stage = BoltFasteningStage.Preliminary });
        var supplyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shots = 0;
        var pcbFinished = false;
        var finalZStops = new List<double>();
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupBoltStart && on)
                io.AutoResponseEnabled = false;
            if (output == OutputIo.PickupBoltStart && !on && pickupBus.StartWrites == 1)
                settings.Motion.ZSpeed = 10;
            if (output == OutputIo.ShootingEscapeForward)
                io.SetInputs((InputIo.ShootingEscapeForward, on), (InputIo.ShootingEscapeBackward, !on));
            if (output == OutputIo.ShootingHeadDown)
                io.SetInputs((InputIo.ShootingHeadDown, on), (InputIo.ShootingHeadUp, !on));
            if (output == OutputIo.ShootingHeadVacuumPump && !on)
                io.SetInput(InputIo.ShootingHeadVacuumDetected, false);
            if (output == OutputIo.ShootBolt && on)
            {
                shots++;
                Assert.Equal(bolts[0].Id, station.ActiveBolt!.Id);
                Assert.Equal(1, pickupBus.StartWrites);
                Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
                Assert.False(io.GetOutput(OutputIo.PickupTableDown));
                Assert.False(io.GetOutput(OutputIo.PickupHeadDown));
                Assert.False(io.GetInput(InputIo.PickupTableUp));
                Assert.True(motion.IsMoving);
                supplyStarted.TrySetResult();
            }
            if (output == OutputIo.ShootingBoltStart && on)
            {
                Assert.True(io.GetInput(InputIo.PickupTableUp));
                Assert.True(io.GetInput(InputIo.PickupHeadUp));
                Assert.False(io.GetOutput(OutputIo.ShootBolt));
            }
            if (output == OutputIo.ShootingBoltStart && !on && shootingBus.StartWrites == 1)
                pcbFinished = true;
        };
        motion.StateChanged += () =>
        {
            if (pcbFinished && !motion.IsMoving)
                finalZStops.Add(motion.Position.Z);
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var run = station.RunAsync(stop.Token, selectedBolts: bolts.Select(bolt => bolt.Id).ToArray());
        try
        {
            await supplyStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, shootingBus.StartWrites);
            if (stopDuringSupply)
            {
                stop.Cancel();
                await run.WaitAsync(TimeSpan.FromSeconds(1));
                Assert.Equal(0, shootingBus.StartWrites);
                Assert.False(work.Completed);
            }
            else
            {
                settings.Motion.ZSpeed = 20_000;
                io.SetInputs((InputIo.PickupHeadUp, true), (InputIo.PickupHeadDown, false),
                    (InputIo.PickupTableUp, true), (InputIo.PickupTableDown, false));
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                io.SetInput(InputIo.ShootingHeadVacuumDetected, true);
                await run.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(1, shootingBus.StartWrites);
                Assert.True(assembly.ShootingBoltResults[bolts[1].Id].Success);
                Assert.True(work.Completed);
                Assert.NotEmpty(finalZStops);
                Assert.All(finalZStops, z => Assert.Equal(0, z));
            }
            Assert.Equal(1, shots);
            Assert.True(assembly.PickupBoltResults[bolts[0].Id].Success);
            Assert.Equal(BoltFasteningStage.Final, assembly.PickupBoltResults[bolts[0].Id].Stage);
            Assert.False(motion.IsMoving);
            Assert.False(io.GetOutput(OutputIo.ShootBolt));
            Assert.False(io.GetOutput(OutputIo.ShootingEscapeForward));
        }
        finally
        {
            stop.Cancel();
            await run.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(ShootingPreparationFailure.None)]
    [InlineData(ShootingPreparationFailure.None, 1.5)]
    [InlineData(ShootingPreparationFailure.Stop)]
    [InlineData(ShootingPreparationFailure.StopAndCleanup)]
    [InlineData(ShootingPreparationFailure.Motion)]
    [InlineData(ShootingPreparationFailure.MotionAndCleanup)]
    [InlineData(ShootingPreparationFailure.Supply)]
    [InlineData(ShootingPreparationFailure.SupplyBeforeTravel)]
    [InlineData(ShootingPreparationFailure.ClearanceLost)]
    [InlineData(ShootingPreparationFailure.CarrierLost)]
    public async Task NextShootingSupplyOverlapsRetractionAndTravelWithoutDuplicateShot(
        ShootingPreparationFailure failure, double arrivalDelaySeconds = 0)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            SafeZ = 5,
            ShootingArrivalDelaySeconds = 0,
            DryRunMilliseconds = 20,
            ShootingDetectionTimeoutMilliseconds = failure is ShootingPreparationFailure.Supply
                or ShootingPreparationFailure.SupplyBeforeTravel ? 150 : 2_000,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        settings.ShootingHead.FasteningZ = 12;
        settings.PickupHead.FasteningZ = 12;
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()),
            new() { TimeoutMilliseconds = 2_000 }) { AutoResponseEnabled = false };
        io.SetInputs((InputIo.BoltFasteningHeatSink1Present, true),
            (InputIo.BoltFasteningBackupPlateUp, true), (InputIo.BoltFasteningStopperDown, true),
            (InputIo.ShootingFeederBoltDetected, true), (InputIo.ShootingEscapeBackward, true));
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        using var pickupBus = new AdcControllerStub();
        var shooting = CreateAdcHead(bus, io, FasteningHead.Shooting,
            new(), 1, "Shooting", 115200);
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, new(), 1, "Pickup", 115200);
        var bolts = new[] { Bolt(1, FasteningHead.Shooting, 20, 30),
            Bolt(2, FasteningHead.Shooting, 30, 40), Bolt(3, FasteningHead.Shooting, 40, 50),
            Bolt(4, FasteningHead.Pickup, 60, 50) };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var stationIo = new WriteNotifyingIo(io);
        var station = new BoltFasteningStation(shooting, pickup, stationIo, motion, new(motion), settings,
            work, new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [.. bolts] } } },
            new() { PickupBoltFeeder = false },
            new BoltFeederUnit(stationIo, new(), new() { PickupBoltFeeder = false }));
        var firstPosition = settings.GetBoltPosition(bolts[0]);
        await station.MoveToXYAsync(firstPosition.X, firstPosition.Y);
        await station.MoveZAsync(firstPosition.Z);
        io.SetOutput(OutputIo.PickupHeadVacuumPump, true);
        io.SetInput(InputIo.PickupHeadVacuumDetected, true);
        var shots = 0;
        var secondSupply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSupplyStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextXyReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long secondPassageAt = 0;
        var nextTravelStarted = false;
        var motionFailure = new IOException("Retraction failed while supplying the next bolt.");
        var supplyCleanupFailure = new IOException("Pending shooting supply could not turn its output off.");
        var finalCleanupFailure = new IOException("Final shooting output OFF failed.");
        var cleanupWrites = 0;
        var failMotion = false;
        stationIo.OutputChanged += (output, on) =>
        {
            if (failure is ShootingPreparationFailure.MotionAndCleanup or ShootingPreparationFailure.StopAndCleanup
                && shots == 2 && output == OutputIo.ShootBolt && !on)
            {
                cleanupWrites++;
                throw cleanupWrites == 1 ? supplyCleanupFailure : finalCleanupFailure;
            }
        };
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootingEscapeForward)
                io.SetInputs((InputIo.ShootingEscapeForward, on),
                    (InputIo.ShootingEscapeBackward, !on && !(arrivalDelaySeconds > 0 && shots == 2)));
            if (output == OutputIo.ShootingBoltStart)
            {
                settings.Motion.ZSpeed = !on && bus.StartWrites == 1 ? 10 : 20_000;
                if (on && bus.StartWrites == 2 && arrivalDelaySeconds > 0)
                {
                    // Task.Delay uses the system timer's resolution.
                    Assert.InRange(Stopwatch.GetElapsedTime(secondPassageAt).TotalSeconds,
                        arrivalDelaySeconds - 0.02, double.MaxValue);
                    Assert.Equal((40d, 50d, settings.SafeZ), motion.Position);
                }
            }
            if (output == OutputIo.PickupTableDown)
                io.SetInputs((InputIo.PickupTableUp, !on), (InputIo.PickupTableDown, on));
            if (output == OutputIo.PickupHeadDown)
                io.SetInputs((InputIo.PickupHeadUp, !on), (InputIo.PickupHeadDown, on));
            if (output == OutputIo.PickupHeadVacuumPump)
                io.SetInput(InputIo.PickupHeadVacuumDetected, on);
            if (output == OutputIo.ShootingHeadVacuumPump && !on)
                io.SetInput(InputIo.ShootingHeadVacuumDetected, false);
            if (output == OutputIo.ShootingHeadDown)
            {
                if (on && station.ActiveBolt?.Id == bolts[2].Id)
                {
                    Assert.False(io.GetOutput(OutputIo.ShootBolt));
                    if (arrivalDelaySeconds > 0)
                        Assert.InRange(Stopwatch.GetElapsedTime(secondPassageAt).TotalSeconds,
                            arrivalDelaySeconds - 0.02, double.MaxValue);
                }
                // Hold the first rise until the test releases its feedback.
                if (on || bus.StartWrites != 1)
                    io.SetInputs((InputIo.ShootingHeadUp, !on), (InputIo.ShootingHeadDown, on));
            }
            if (output == OutputIo.ShootBolt && on)
            {
                shots++;
                if (shots == 2)
                {
                    settings.ShootingArrivalDelaySeconds = arrivalDelaySeconds;
                    Assert.Equal(bolts[0].Id, station.ActiveBolt!.Id);
                    Assert.Equal(1, bus.StartWrites);
                    Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
                    Assert.False(io.GetOutput(OutputIo.ShootingHeadDown));
                    Assert.False(io.GetInput(InputIo.ShootingHeadUp));
                    Assert.True(motion.IsMoving);
                    secondSupply.TrySetResult();
                }
                else
                {
                    io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                    io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                    io.SetInput(InputIo.ShootingHeadVacuumDetected, true);
                }
            }
            if (output == OutputIo.ShootBolt && !on && shots == 2)
                secondSupplyStopped.TrySetResult();
        };
        motion.StateChanged += () =>
        {
            if (station.ActiveBolt?.Id == bolts[2].Id && motion.IsMovingHorizontal)
            {
                nextTravelStarted = true;
                settings.Motion.ZSpeed = 20_000;
            }
        };
        motion.PositionChanged += (x, y, z) =>
        {
            if (failMotion)
                throw motionFailure;
            if (station.ActiveBolt?.Id == bolts[2].Id && bus.StartWrites == 1 && (x != 20 || y != 30))
            {
                if (motion.IsMovingHorizontal)
                    Assert.True(station.IsHorizontalMoveAllowed);
                if ((x, y, z) == (40d, 50d, settings.SafeZ))
                    nextXyReached.TrySetResult();
            }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = station.RunAsync(stop.Token, selectedBolts: [bolts[0].Id, bolts[2].Id, bolts[3].Id],
            resultReceived: (bolt, result) =>
            {
                if (bolt.Id == bolts[0].Id && failure == ShootingPreparationFailure.ClearanceLost)
                    io.SetInputs((InputIo.ShootingHeadUp, false), (InputIo.ShootingHeadDown, false));
            });
        var results = work.GetAssembly(HeatSinkSlot.HeatSink1).ShootingBoltResults;
        try
        {
            await secondSupply.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(nextXyReached.Task.IsCompleted);
            switch (failure)
            {
                case ShootingPreparationFailure.None:
                    if (arrivalDelaySeconds > 0)
                    {
                        secondPassageAt = Stopwatch.GetTimestamp();
                        io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                        io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                        io.SetInput(InputIo.ShootingHeadVacuumDetected, true);
                    }
                    io.SetInputs((InputIo.ShootingHeadUp, true), (InputIo.ShootingHeadDown, false));
                    Assert.True(await WaitUntilAsync(() => nextXyReached.Task.IsCompleted || run.IsCompleted, TimeSpan.FromSeconds(2)),
                        $"Step={station.NextStep}, position={motion.Position}, pickup={station.PickupHeadPosition}, shooting={station.ShootingHeadPosition}, table={station.PickupTablePosition}, run={run.Status}");
                    if (run.IsCompleted)
                        await run;
                    Assert.True(nextXyReached.Task.IsCompleted);
                    Assert.Equal(settings.SafeZ, motion.Position.Z);
                    Assert.True(io.GetInput(InputIo.ShootingHeadUp));
                    Assert.False(io.GetOutput(OutputIo.ShootingHeadDown));
                    if (arrivalDelaySeconds > 0)
                    {
                        Assert.True(Stopwatch.GetElapsedTime(secondPassageAt).TotalSeconds < arrivalDelaySeconds);
                        Assert.False(io.GetInput(InputIo.ShootingEscapeBackward));
                    }
                    Assert.True(io.GetOutput(OutputIo.ShootBolt));
                    Assert.Equal(1, bus.StartWrites); // Travel is complete; supply still owns the next START.
                    Assert.Equal(2, shots);
                    if (arrivalDelaySeconds == 0)
                    {
                        io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                        io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                        io.SetInput(InputIo.ShootingHeadVacuumDetected, true);
                    }
                    await run.WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.Equal(3, bus.StartWrites);
                    Assert.Equal(1, pickupBus.StartWrites);
                    Assert.Equal(new[] { bolts[0].Id, bolts[2].Id }.Order(), results.Keys.Order());
                    Assert.True(work.GetAssembly(HeatSinkSlot.HeatSink1).PickupBoltResults[bolts[3].Id].Success);
                    break;
                case ShootingPreparationFailure.Stop:
                    stop.Cancel();
                    await run.WaitAsync(TimeSpan.FromSeconds(1));
                    break;
                case ShootingPreparationFailure.Motion:
                    failMotion = true;
                    Assert.Same(motionFailure, await Assert.ThrowsAsync<IOException>(
                        () => run.WaitAsync(TimeSpan.FromSeconds(1))));
                    break;
                case ShootingPreparationFailure.MotionAndCleanup or ShootingPreparationFailure.StopAndCleanup:
                    if (failure == ShootingPreparationFailure.StopAndCleanup)
                        stop.Cancel();
                    else
                        failMotion = true;
                    var failures = (await Assert.ThrowsAsync<AggregateException>(
                        () => run.WaitAsync(TimeSpan.FromSeconds(1)))).Flatten().InnerExceptions;
                    if (failure == ShootingPreparationFailure.MotionAndCleanup)
                        Assert.Contains(motionFailure, failures);
                    Assert.Contains(supplyCleanupFailure, failures);
                    Assert.Contains(finalCleanupFailure, failures);
                    Assert.Equal(2, cleanupWrites);
                    Assert.False(nextTravelStarted);
                    break;
                case ShootingPreparationFailure.Supply:
                    io.SetInputs((InputIo.ShootingHeadUp, true), (InputIo.ShootingHeadDown, false));
                    var error = await Assert.ThrowsAsync<IoTimeoutException>(() => run.WaitAsync(TimeSpan.FromSeconds(2)));
                    Assert.Equal(InputIo.ShootingTubeBoltDetected, error.Input);
                    break;
                case ShootingPreparationFailure.SupplyBeforeTravel:
                    await secondSupplyStopped.Task.WaitAsync(TimeSpan.FromSeconds(1));
                    io.SetInputs((InputIo.ShootingHeadUp, true), (InputIo.ShootingHeadDown, false));
                    await Assert.ThrowsAsync<IoTimeoutException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.False(nextTravelStarted);
                    break;
                case ShootingPreparationFailure.ClearanceLost:
                    io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                    io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                    await secondSupplyStopped.Task.WaitAsync(TimeSpan.FromSeconds(1));
                    io.SetInputs((InputIo.ShootingHeadUp, true), (InputIo.ShootingHeadDown, false));
                    await Assert.ThrowsAsync<MotionInterlockException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.False(nextTravelStarted);
                    Assert.True(io.GetOutput(OutputIo.ShootingHeadVacuumPump));
                    break;
                case ShootingPreparationFailure.CarrierLost:
                    io.SetInput(InputIo.BoltFasteningHeatSink1Present, false);
                    await Assert.ThrowsAsync<MotionInterlockException>(() => run.WaitAsync(TimeSpan.FromSeconds(1)));
                    Assert.False(nextTravelStarted);
                    break;
            }
            Assert.Equal(2, shots); // Neither the unselected bolt nor the following pickup causes another shot.
            Assert.False(motion.IsMoving);
            Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
            Assert.False(io.GetOutput(OutputIo.ShootBolt));
            Assert.False(io.GetOutput(OutputIo.ShootingEscapeForward));
            Assert.False(station.IsRunning);
            Assert.Null(station.Step);
            Assert.False(work.Completed);
            Assert.True(results[bolts[0].Id].Success); // A next-supply failure cannot erase the completed bolt.
            if (failure != ShootingPreparationFailure.None)
            {
                Assert.Equal(1, bus.StartWrites);
                Assert.Single(results);
            }
            if (failure is ShootingPreparationFailure.Stop or ShootingPreparationFailure.StopAndCleanup)
            {
                io.SetInputs((InputIo.ShootingHeadUp, true), (InputIo.ShootingHeadDown, false));
                settings.Motion.ZSpeed = 20_000;
                using var restart = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await station.RunAsync(restart.Token, selectedBolts: [bolts[0].Id]);
                Assert.Equal(3, shots); // Restart supplies the first selected bolt afresh.
                Assert.Equal(2, bus.StartWrites);
            }
        }
        finally
        {
            stop.Cancel();
            await run.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AdcEventOrDryRunRaisesHeadAndContinuesToNextBolt(bool fasteningNg, bool dryRun)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryPreset = 3,
            ShootingPcbPreset = 2,
            SafeZ = 5,
            DryRunMilliseconds = 30,
            ShootingArrivalDelaySeconds = 0,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        settings.ShootingHead.FasteningZ = 12;
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        if (fasteningNg)
        {
            bus.ResultReplies.Enqueue(AdcFasteningResult.FromRegisters(
                [1, 250, 2, 100, 80, 1000, 0, 0, 0, 1, 0, 0, (ushort)AdcEventStatus.FasteningNg, 0]));
        }
        else
        {
            bus.ResultStatus = AdcEventStatus.Error;
            bus.ResultError = 42;
        }
        var head = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        var pickup = CreateAdcHead(new VirtualAdcBus(), io, FasteningHead.Pickup, new(), 2, "Virtual", 115200);
        var units = new UnitSettings { ShootingBoltFeeder = !dryRun };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var layout = new PcbLayout
        {
            BoltPoints = [Bolt(1, FasteningHead.Shooting, 20, 30), Bolt(2, FasteningHead.Shooting, 30, 40)],
        };
        if (!dryRun)
        {
            foreach (var point in layout.BoltPoints)
                point.FeedDistance = 0.5;
        }
        var station = new BoltFasteningStation(head, pickup, io, motion, new MotionStatus(motion), settings,
            work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = layout } }, units,
            new BoltFeederUnit(io, new(), units));
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        var raisedAfterResult = false;
        motion.PositionChanged += (x, y, z) =>
        {
            if (!dryRun && z > settings.ShootingHead.FasteningZ)
                bus.SuppressCompletion = false;
        };
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootingBoltStart && on)
                bus.SuppressCompletion = true;
            if (output == OutputIo.ShootBolt && on)
            {
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                io.SetInput(InputIo.ShootingHeadVacuumDetected, true);
            }
        };
        assembly.ResultsChanged += updated =>
        {
            if (updated.ShootingBoltResults.ContainsKey(VirtualTestSupport.BoltId(1)))
            {
                Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
                Assert.False(bus.Running);
                Assert.Equal(StationCylinderState.Up, station.ShootingHeadPosition);
                Assert.Equal(updated.ShootingBoltResults.Count == 1 ? settings.SafeZ : 0, motion.Position.Z);
                raisedAfterResult = true;
            }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = station.RunAsync(stop.Token);
        try
        {
            Assert.True(await WaitUntilAsync(() => work.Completed || run.IsCompleted, TimeSpan.FromSeconds(4)));
            Assert.True(work.Completed, run.Exception?.ToString());
            Assert.True(raisedAfterResult);
            Assert.Equal(2, bus.StartWrites);
            Assert.Equal(fasteningNg || dryRun ? 0 : 2, bus.ResetWrites);
            Assert.Equal(2, bus.StopWrites);
            Assert.Equal(2, assembly.ShootingBoltResults.Count);
            Assert.True(io.GetOutput(OutputIo.ShootingBoltPreset2));
            Assert.False(io.GetOutput(OutputIo.ShootingBoltPreset1));
            Assert.False(io.GetOutput(OutputIo.ShootingBoltPreset3));
            if (dryRun)
            {
                Assert.Equal(AssemblyResult.Ng, assembly.FasteningResult);
                Assert.All(assembly.ShootingBoltResults.Values, result =>
                {
                    Assert.Equal(BoltResultSource.DryRun, result.Source);
                    Assert.Null(result.Torque);
                    Assert.Null(result.Error);
                });
                Assert.Equal(StationCylinderState.Up, station.ShootingHeadPosition);
                return;
            }
            if (fasteningNg)
            {
                Assert.False(assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Success);
                Assert.Equal(0.8, assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Torque);
                Assert.Equal((ushort)AdcEventStatus.FasteningNg, assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Controller!.StatusCode);
                Assert.True(assembly.ShootingBoltResults[VirtualTestSupport.BoltId(2)].Success);
                Assert.NotNull(assembly.ShootingBoltResults[VirtualTestSupport.BoltId(2)].Controller);
                Assert.Equal(AssemblyResult.Ng, assembly.FasteningResult);
            }
            else
            {
                Assert.False(assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Success);
                Assert.Contains("42", assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Error);
                Assert.False(assembly.ShootingBoltResults[VirtualTestSupport.BoltId(2)].Success); // A second START must occur, not reuse the old Error event.
                Assert.Equal(AssemblyResult.Ng, assembly.FasteningResult);
            }
            Assert.Equal(StationCylinderState.Up, station.ShootingHeadPosition);
            Assert.All(assembly.ShootingBoltResults.Values.Where(result => result.Controller is not null), result =>
            {
                Assert.Equal((ushort)2, result.Controller!.Preset);
                Assert.Equal((ushort)80, result.Controller.TorqueCompensationPercent);
            });
        }
        finally
        {
            stop.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task ShootingRequiresCurrentlyEmptyTubeBeforeAdvancingEscape()
    {
        var settings = new BoltFasteningSettings { ShootingDetectionTimeoutMilliseconds = 100 };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings()), new() { TimeoutMilliseconds = 100 })
        { AutoResponseEnabled = false };
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        var head = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        var station = CreateFastening(head, head, io, motion, settings);
        io.SetInputs((InputIo.ShootingEscapeBackward, true), (InputIo.ShootingFeederBoltDetected, true),
            (InputIo.ShootingTubeBoltDetected, true));
        var advanced = false;
        io.OutputChanged += (output, on) => advanced |= output == OutputIo.ShootingEscapeForward && on;
        var scheduler = new ConcurrentExclusiveSchedulerPair();
        try
        {
            await Task.Factory.StartNew(async () =>
            {
                var shooting = station.ShootBoltAsync();
                io.SetInput(InputIo.ShootingTubeBoltDetected, false);
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                var failure = await Assert.ThrowsAsync<IoTimeoutException>(() => shooting);

                Assert.Equal(InputIo.ShootingTubeBoltDetected, failure.Input);
                Assert.False(advanced);
                Assert.False(io.GetOutput(OutputIo.ShootBolt));
            }, CancellationToken.None, TaskCreationOptions.None, scheduler.ExclusiveScheduler).Unwrap();
        }
        finally
        {
            scheduler.Complete();
            await scheduler.Completion;
        }
    }

    [Theory]
    [InlineData(InputIo.ShootingTubeBoltDetected, true)]
    [InlineData(InputIo.ShootingTubeBoltDetected, false)]
    public async Task ShootingDetectionUsesItsOwnTimeoutAndStopsTheShot(InputIo input, bool value)
    {
        var settings = new BoltFasteningSettings { ShootingDetectionTimeoutMilliseconds = 50 };
        var io = new VirtualIoService(
            new BoltFasteningHardwareSettings().Outputs,
            new MachineOptions { TimeoutMilliseconds = 5 })
        { AutoResponseEnabled = false };
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        using var shootingBus = new VirtualAdcBus();
        var gantry = VirtualTestSupport.CreateFastening(
            CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new(), 2, "Virtual", 115200),
            CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200),
            io, motion, settings);
        io.Initialize();
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        io.SetInput(InputIo.ShootingEscapeBackward, true);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootingEscapeForward)
                io.SetInputs((InputIo.ShootingEscapeForward, on), (InputIo.ShootingEscapeBackward, !on));
            else if (output == OutputIo.ShootBolt && on && !value)
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
        };

        var error = await Assert.ThrowsAsync<IoTimeoutException>(() => gantry.ShootBoltAsync());

        Assert.Contains(input.GetDescription(), error.Message);
        Assert.Contains("timeout (50 ms)", error.Message);
        Assert.False(io.GetOutput(OutputIo.ShootBolt));
        Assert.False(io.GetOutput(OutputIo.ShootingEscapeForward));
        Assert.True(io.GetInput(InputIo.ShootingEscapeBackward));
    }

    [Fact]
    public async Task CancellingEscapeAdvanceReturnsItBackward()
    {
        var settings = new BoltFasteningSettings();
        var io = new VirtualIoService(new BoltFasteningHardwareSettings().Outputs, new())
        { AutoResponseEnabled = false };
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        using var shootingBus = new VirtualAdcBus();
        var station = VirtualTestSupport.CreateFastening(
            CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new(), 2, "Virtual", 115200),
            CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200), io, motion, settings);
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        io.SetInput(InputIo.ShootingEscapeBackward, true);
        using var stop = new CancellationTokenSource();
        io.OutputChanged += (output, on) =>
        {
            if (output != OutputIo.ShootingEscapeForward)
                return;
            io.SetInput(InputIo.ShootingEscapeBackward, !on);
            if (on)
                stop.Cancel(); // Cancel before Forward completion feedback arrives.
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => station.ShootBoltAsync(stop.Token));

        Assert.False(io.GetOutput(OutputIo.ShootingEscapeForward));
        Assert.True(io.GetInput(InputIo.ShootingEscapeBackward));
        Assert.False(io.GetOutput(OutputIo.ShootBolt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShootingArrivalUsesSecondsWithoutVacuumAndStopCancelsDelay(bool stopDuringDelay)
    {
        var settings = new BoltFasteningSettings
        {
            ShootingArrivalDelaySeconds = 0.2,
            ShootingDetectionTimeoutMilliseconds = 500,
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.ShootingArrivalDelaySeconds = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.ShootingArrivalDelaySeconds = double.NaN);
        var io = new VirtualIoService(new BoltFasteningHardwareSettings().Outputs, new())
        { AutoResponseEnabled = false };
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        using var shootingBus = new VirtualAdcBus();
        var gantry = VirtualTestSupport.CreateFastening(
            CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new(), 2, "Virtual", 115200), CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200),
            io, motion, settings);
        io.Initialize();
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        io.SetInput(InputIo.ShootingEscapeBackward, true);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootingEscapeForward)
                // Backward feedback deliberately never arrives after the first advance.
                io.SetInputs((InputIo.ShootingEscapeForward, on), (InputIo.ShootingEscapeBackward, false));
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var shot = gantry.ShootBoltAsync(stop.Token);
        Assert.True(io.GetOutput(OutputIo.ShootBolt));
        Assert.True(io.GetOutput(OutputIo.ShootingHeadVacuumPump));
        Assert.False(shot.IsCompleted);
        var arrival = Stopwatch.StartNew();
        io.SetInput(InputIo.ShootingTubeBoltDetected, true);
        await Task.Delay(20);
        Assert.True(io.GetInput(InputIo.ShootingEscapeForward));
        io.SetInput(InputIo.ShootingTubeBoltDetected, false);
        try
        {
            Assert.True(await WaitUntilAsync(() => !io.GetOutput(OutputIo.ShootingEscapeForward),
                TimeSpan.FromMilliseconds(100)));
            Assert.False(io.GetInput(InputIo.ShootingEscapeBackward));
            Assert.False(shot.IsCompleted); // Backward is commanded on passage; only arrival time remains.
            Assert.True(io.GetOutput(OutputIo.ShootBolt));
            if (stopDuringDelay)
            {
                // Passage was observed, but the arrival delay has not completed.
                await Task.Delay(30);
                Assert.False(shot.IsCompleted);
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shot);
            }
            else
            {
                await shot.WaitAsync(TimeSpan.FromSeconds(1));
                Assert.True(arrival.Elapsed >= TimeSpan.FromSeconds(0.18));
            }
            Assert.False(io.GetInput(InputIo.ShootingHeadVacuumDetected));
            Assert.False(io.GetOutput(OutputIo.ShootBolt));
        }
        finally
        {
            stop.Cancel();
            await shot.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task ShootingFeederRunsThroughEscapeTravelAndStopsAfterLatestDetection()
    {
        var settings = new BoltFeederSettings();
        Assert.Equal(3_000, settings.ShootingRunOnMilliseconds);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.ShootingRunOnMilliseconds = -1);
        settings.ShootingRunOnMilliseconds = 200;
        var io = new VirtualIoService(new BoltFeederHardwareSettings().Outputs, new())
        { AutoResponseEnabled = false };
        io.SetInput(InputIo.ShootingEscapeForward, true);
        io.SetInput(InputIo.ShootingFeederBoltDetected, false);
        io.SetInput(InputIo.PickupFeederBoltDetected, true);
        io.SetOutput(OutputIo.ShootingEscapeForward, true);
        io.SetOutput(OutputIo.ShootingFeederOff, true);
        var physicalEvents = new WriteNotifyingIo(io);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var feederWrites = 0;
        var shootingControlWrites = 0;
        physicalEvents.OutputChanged += (output, value) =>
        {
            if (output is OutputIo.ShootingEscapeForward or OutputIo.ShootBolt)
                Interlocked.Increment(ref shootingControlWrites);
            if (output == OutputIo.ShootingFeederOff && Interlocked.Increment(ref feederWrites) >= 50)
                stop.Cancel(); // Bound a self-waking regression instead of hanging the test.
        };
        var feeder = new BoltFeederUnit(physicalEvents, settings, new());
        var run = feeder.RunAsync(stop.Token);
        try
        {
            Assert.False(run.IsCompleted);
            Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));
            var beforeReturn = Volatile.Read(ref feederWrites);
            await Task.Delay(50);
            Assert.Equal(beforeReturn, Volatile.Read(ref feederWrites));
            // Keep feeding while the escape is between its end sensors, too.
            io.SetInput(InputIo.ShootingEscapeForward, false);
            await Task.Delay(30);
            Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));

            // Returning to BACKWARD does not start the run-on timer; detection does.
            io.SetInputs((InputIo.ShootingEscapeForward, false), (InputIo.ShootingEscapeBackward, true));
            await Task.Delay(250);
            Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));
            io.SetInput(InputIo.ShootingFeederBoltDetected, true);
            await Task.Delay(100);
            Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));
            // A detection loss restarts the full run-on period from the next ON edge.
            io.SetInput(InputIo.ShootingFeederBoltDetected, false);
            var detected = Stopwatch.StartNew();
            io.SetInput(InputIo.ShootingFeederBoltDetected, true);
            await Task.Delay(120);
            Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));
            Assert.True(await WaitUntilAsync(() => io.GetOutput(OutputIo.ShootingFeederOff),
                TimeSpan.FromSeconds(1)));
            Assert.True(detected.ElapsedMilliseconds >= 190);
            Assert.True(io.GetInput(InputIo.ShootingFeederBoltDetected));
            // Other feeder and escape edges must not restart this bolt's run-on.
            io.SetInput(InputIo.PickupFeederBoltDetected, false);
            io.SetInput(InputIo.PickupFeederBoltDetected, true);
            io.SetInputs((InputIo.ShootingEscapeBackward, false), (InputIo.ShootingEscapeForward, true));
            await Task.Delay(50);
            Assert.True(io.GetOutput(OutputIo.ShootingFeederOff));
            var stoppedWrites = Volatile.Read(ref feederWrites);
            await Task.Delay(50);
            Assert.Equal(stoppedWrites, Volatile.Read(ref feederWrites));
            Assert.False(run.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            await run;
        }
        Assert.Equal(0, shootingControlWrites);
    }

    [Fact]
    public async Task NewlyConsumedFeederBoltStartsANewEmptyTimeout()
    {
        var io = new VirtualIoService(new BoltFeederHardwareSettings().Outputs, new())
        { AutoResponseEnabled = false };
        io.SetInput(InputIo.PickupFeederBoltDetected, true);
        var monitoredIo = new WriteNotifyingIo(io);
        var feeder = new BoltFeederUnit(monitoredIo,
            new() { PickupTimeoutMilliseconds = 250 }, new() { ShootingBoltFeeder = false });
        using var stop = new CancellationTokenSource();
        monitoredIo.BeforeInputRead = input =>
        {
            if (input != InputIo.PickupFeederBoltDetected)
                return;
            monitoredIo.BeforeInputRead = null;
            // The bolt is consumed while the first sensor read is in progress.
            Thread.Sleep(300);
            io.SetInput(input, false);
        };

        var run = feeder.RunAsync(stop.Token);
        try
        {
            Assert.False(run.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            await run.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        await run;
    }

    [Fact]
    public async Task StopDuringFeederSensorReadDoesNotRaiseAnEmptyAlarm()
    {
        var io = new VirtualIoService(new BoltFeederHardwareSettings().Outputs, new())
        { AutoResponseEnabled = false };
        io.SetInput(InputIo.ShootingEscapeBackward, true);
        var monitoredIo = new WriteNotifyingIo(io);
        var feeder = new BoltFeederUnit(monitoredIo,
            new() { ShootingTimeoutMilliseconds = 50 }, new() { PickupBoltFeeder = false });
        using var stop = new CancellationTokenSource();
        monitoredIo.BeforeInputRead = input =>
        {
            if (input != InputIo.ShootingFeederBoltDetected)
                return;
            monitoredIo.BeforeInputRead = null;
            Thread.Sleep(80);
            stop.Cancel();
        };

        await feeder.RunAsync(stop.Token);

        Assert.False(feeder.IsRunning);
        Assert.True(io.GetOutput(OutputIo.ShootingFeederOff));
    }

    [Fact]
    public async Task ShootingFeederMissingBoltTimesOutAfterEscapeReturnsAndStopsFeeding()
    {
        var io = new VirtualIoService(new BoltFeederHardwareSettings().Outputs, new())
        { AutoResponseEnabled = false };
        var feeder = new BoltFeederUnit(io,
            new() { ShootingTimeoutMilliseconds = 50 }, new() { PickupBoltFeeder = false });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var run = feeder.RunAsync(stop.Token);
        try
        {
            await Task.Delay(100);
            Assert.False(run.IsCompleted);
            Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));
            io.SetInput(InputIo.ShootingEscapeBackward, true);
            await Assert.ThrowsAsync<IoTimeoutException>(() => run);
            Assert.True(io.GetOutput(OutputIo.ShootingFeederOff));
        }
        finally
        {
            stop.Cancel();
            await run.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task PickupEmptyAlarmKeepsShootingRunOnAndTimeoutActive()
    {
        var io = new VirtualIoService(new BoltFeederHardwareSettings().Outputs, new())
        { AutoResponseEnabled = false };
        io.SetInput(InputIo.ShootingEscapeBackward, true);
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        var feeder = new BoltFeederUnit(io, new()
        {
            PickupTimeoutMilliseconds = 0,
            ShootingTimeoutMilliseconds = 200,
            ShootingRunOnMilliseconds = 50,
        }, new());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var run = feeder.RunAsync(stop.Token);
        try
        {
            Assert.NotNull(feeder.PickupEmptyAlarm);
            Assert.Null(feeder.ShootingEmptyAlarm);
            Assert.False(run.IsCompleted);
            Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));
            Assert.True(await WaitUntilAsync(() => io.GetOutput(OutputIo.ShootingFeederOff),
                TimeSpan.FromSeconds(1)));
            io.SetInput(InputIo.ShootingFeederBoltDetected, false);
            Assert.True(await WaitUntilAsync(() => !io.GetOutput(OutputIo.ShootingFeederOff),
                TimeSpan.FromSeconds(1)));
            await Assert.ThrowsAsync<IoTimeoutException>(() => run);
            Assert.Equal(InputIo.ShootingFeederBoltDetected, feeder.ShootingEmptyAlarm?.Input);
            Assert.True(io.GetOutput(OutputIo.ShootingFeederOff));
        }
        finally
        {
            stop.Cancel();
            await run.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task StopDuringShootingFeederRunOnStopsImmediately()
    {
        var io = new VirtualIoService(new BoltFeederHardwareSettings().Outputs, new())
        { AutoResponseEnabled = false };
        io.SetInput(InputIo.ShootingEscapeBackward, true);
        io.SetInput(InputIo.ShootingFeederBoltDetected, false);
        var feeder = new BoltFeederUnit(io, new(), new() { PickupBoltFeeder = false });
        using var stop = new CancellationTokenSource();
        var run = feeder.RunAsync(stop.Token);
        io.SetInput(InputIo.ShootingFeederBoltDetected, true);
        Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(io.GetOutput(OutputIo.ShootingFeederOff));
    }

    [Fact]
    public async Task ShootingEscapeDoesNotWaitForFeederRunOn()
    {
        var io = new VirtualIoService(
            Outputs(new BoltFeederHardwareSettings(), new BoltFasteningHardwareSettings()), new())
        { AutoResponseEnabled = false };
        io.SetInput(InputIo.ShootingEscapeBackward, true);
        io.SetInput(InputIo.ShootingFeederBoltDetected, false);
        var feeder = new BoltFeederUnit(io, new(), new() { PickupBoltFeeder = false });
        var settings = new BoltFasteningSettings { ShootingArrivalDelaySeconds = 0 };
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        using var shootingBus = new VirtualAdcBus();
        var station = CreateFastening(
            CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new(), 2, "Virtual", 115200), CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200),
            io, motion, settings);
        var forwarded = false;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.ShootingEscapeForward)
            {
                forwarded |= on;
                io.SetInputs((InputIo.ShootingEscapeForward, on), (InputIo.ShootingEscapeBackward, !on));
            }
            if (output == OutputIo.ShootBolt && on)
            {
                io.SetInput(InputIo.ShootingTubeBoltDetected, true);
                io.SetInput(InputIo.ShootingTubeBoltDetected, false);
            }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var run = feeder.RunAsync(stop.Token);
        try
        {
            io.SetInput(InputIo.ShootingFeederBoltDetected, true);
            Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));
            await station.ShootBoltAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(1));

            Assert.True(forwarded);
            Assert.True(io.GetInput(InputIo.ShootingEscapeBackward));
            Assert.False(io.GetOutput(OutputIo.ShootBolt));
        }
        finally
        {
            stop.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task ShootingFeederKeepsTheNextBoltReady()
    {
        var io = new VirtualIoService(
            Outputs(new BoltFeederHardwareSettings(), new BoltFasteningHardwareSettings()), new MachineOptions());
        _ = new VirtualMachine(io, []);
        var feeder = new BoltFeederUnit(
            io,
            new BoltFeederSettings { ShootingTimeoutMilliseconds = 500, ShootingRunOnMilliseconds = 30 },
            new() { PickupBoltFeeder = false });
        var settings = new BoltFasteningSettings();
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        var head = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        var station = CreateFastening(head, head, io, motion, settings);
        var refillCount = 0;
        var runCount = 0;
        io.OutputChanged += (output, value) =>
        {
            if (output == OutputIo.ShootingFeederOff && !value)
            {
                Interlocked.Increment(ref runCount);
            }
        };
        io.InputChanged += (input, value) =>
        {
            if (input == InputIo.ShootingFeederBoltDetected && value)
            {
                Interlocked.Increment(ref refillCount);
            }
        };

        io.Initialize();
        // Only the bolt station returns an escape left forward; feeder start/stop must not move it.
        await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.ShootingEscapeForward, true);
        feeder.Stop();
        Assert.True(io.GetOutput(OutputIo.ShootingFeederOff));
        Assert.True(io.GetOutput(OutputIo.ShootingEscapeForward));
        using var cancellation = new CancellationTokenSource();
        var run = feeder.RunAsync(cancellation.Token);
        Assert.True(io.GetOutput(OutputIo.ShootingEscapeForward));
        var stationRun = station.RunAsync(cancellation.Token);
        try
        {
            Assert.True(await WaitUntilAsync(
                () => runCount == 1
                    && io.GetInput(InputIo.ShootingFeederBoltDetected)
                    && io.GetOutput(OutputIo.ShootingFeederOff),
                TimeSpan.FromSeconds(1)));
            await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.ShootingEscapeForward, true);
            // Keep feeding while escape is forward, without starting the refill timeout yet.
            await Task.Delay(600);
            Assert.False(run.IsCompleted);
            Assert.False(io.GetInput(InputIo.ShootingFeederBoltDetected));
            Assert.False(io.GetOutput(OutputIo.ShootingFeederOff));
            Assert.Equal(2, runCount);
            await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.ShootingEscapeForward, false);
            Assert.True(await WaitUntilAsync(
                () => runCount == 2
                    && refillCount == 2
                    && io.GetInput(InputIo.ShootingFeederBoltDetected)
                    && io.GetOutput(OutputIo.ShootingFeederOff),
                TimeSpan.FromSeconds(1)));
            Assert.True(io.GetInput(InputIo.ShootingEscapeBackward));
            Assert.False(io.GetOutput(OutputIo.ShootingEscapeForward));
        }
        finally
        {
            cancellation.Cancel();
            await Task.WhenAll(run, stationRun);
        }
        Assert.True(io.GetOutput(OutputIo.ShootingFeederOff));
    }

    [Theory]
    [InlineData(FasteningHead.Pickup, false, false)]
    [InlineData(FasteningHead.Pickup, true, false)]
    [InlineData(FasteningHead.Shooting, false, false)]
    [InlineData(FasteningHead.Shooting, false, true)]
    public async Task StartDelayAppliesAfterHeadDownAndReady(FasteningHead boltHead, bool final, bool cancel)
    {
        const int DelayMilliseconds = 150;
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            PickupPosition = new(),
            FirstFasteningHead = FasteningHead.Pickup,
            MonitorTorqueCurves = false,
            PickupPreliminaryStartDelayMilliseconds = boltHead == FasteningHead.Pickup && !final ? DelayMilliseconds : 5_000,
            PickupFinalStartDelayMilliseconds = final ? DelayMilliseconds : 5_000,
            ShootingPcbStartDelayMilliseconds = boltHead == FasteningHead.Shooting ? DelayMilliseconds : 5_000,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var pickupBus = new AdcControllerStub();
        using var shootingBus = new AdcControllerStub();
        var connection = new HantasSettings { PresetSettleMilliseconds = 0 };
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, connection, 1, "Pickup", 115200);
        var shooting = CreateAdcHead(shootingBus, io, FasteningHead.Shooting, connection, 1, "Shooting", 115200);
        var bolt = new BoltPoint
        {
            Head = boltHead, FasteningX = 10, FasteningY = 10,
        };
        var units = new UnitSettings { PickupBoltFeeder = false, ShootingBoltFeeder = false };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(shooting, pickup, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        if (final)
            work.GetAssembly(HeatSinkSlot.HeatSink1).RecordBolt(FasteningHead.Pickup, bolt.Id,
                new BoltResult(true, 1) { Stage = BoltFasteningStage.Preliminary });
        var bus = boltHead == FasteningHead.Pickup ? pickupBus : shootingBus;
        var down = boltHead == FasteningHead.Pickup ? InputIo.PickupHeadDown : InputIo.ShootingHeadDown;
        var start = boltHead == FasteningHead.Pickup ? OutputIo.PickupBoltStart : OutputIo.ShootingBoltStart;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        long downAt = 0;
        long readyAt = 0;
        var started = false;
        bus.Monitor.Sampled += sample =>
        {
            if (readyAt == 0 && sample.Status is { Ready: true })
                readyAt = Stopwatch.GetTimestamp();
        };
        io.InputChanged += (input, on) =>
        {
            if (input != down || !on)
                return;
            downAt = Stopwatch.GetTimestamp();
            if (cancel)
                stop.CancelAfter(50);
        };
        io.OutputChanged += (output, on) =>
        {
            if (output != start || !on)
                return;
            Assert.True(downAt > 0 && readyAt > 0);
            Assert.True(Stopwatch.GetElapsedTime(Math.Max(downAt, readyAt)).TotalMilliseconds >= DelayMilliseconds - 10);
            started = true;
            stop.Cancel();
        };
        await station.RunAsync(stop.Token, selectedBolts: [bolt.Id]);
        Assert.True(downAt > 0 && readyAt > 0);
        Assert.Equal(!cancel, started);
        Assert.Equal(cancel ? 0 : 1, bus.StartWrites);
        Assert.False(io.GetOutput(start));
        Assert.False(work.Completed);
        Assert.False(motion.IsMoving);
    }

    [Theory]
    [InlineData(FasteningHead.Pickup, false, false)]
    [InlineData(FasteningHead.Shooting, false, false)]
    [InlineData(FasteningHead.Pickup, false, true)]
    [InlineData(FasteningHead.Shooting, false, true)]
    [InlineData(FasteningHead.Pickup, true, false)]
    [InlineData(FasteningHead.Pickup, true, true)]
    [InlineData(FasteningHead.Pickup, false, false, true)]
    public async Task HeadDownMustCompleteBeforeRun(FasteningHead boltHead, bool final, bool cancel, bool pickupFeeding = false)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            PickupPreliminaryStartAfterHeadDown = pickupFeeding,
            PickupPosition = new(),
            FirstFasteningHead = FasteningHead.Pickup,
            ShootingHead = new() { FasteningZ = 12 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()),
            new() { TimeoutMilliseconds = 1_000 });
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var pickupBus = new AdcControllerStub();
        using var shootingBus = new AdcControllerStub();
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, new(), 1, "Pickup", 115200);
        var shooting = CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new(), 1, "Shooting", 115200);
        var bolt = new BoltPoint
        {
            Head = boltHead, FasteningX = 10, FasteningY = 10,
        };
        var units = new UnitSettings { PickupBoltFeeder = pickupFeeding, ShootingBoltFeeder = false };
        io.SetInput(InputIo.PickupHeadVacuumDetected, pickupFeeding);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(shooting, pickup, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        var preliminary = final
            ? assembly.RecordBolt(FasteningHead.Pickup, bolt.Id, new(true, 1) { Stage = BoltFasteningStage.Preliminary })
            : null;
        var tool = boltHead;
        var output = tool == FasteningHead.Pickup ? OutputIo.PickupHeadDown : OutputIo.ShootingHeadDown;
        var up = tool == FasteningHead.Pickup ? InputIo.PickupHeadUp : InputIo.ShootingHeadUp;
        var down = tool == FasteningHead.Pickup ? InputIo.PickupHeadDown : InputIo.ShootingHeadDown;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        io.OutputChanged += (signal, on) =>
        {
            if (signal == OutputIo.PickupTableDown)
                io.SetInputs((InputIo.PickupTableUp, !on), (InputIo.PickupTableDown, on));
            if (signal != output || !on)
                return;
            Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
            Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
            io.AutoResponseEnabled = false;
            io.SetInputs((up, false), (down, false));
            if (cancel)
                stop.Cancel();
        };
        var run = station.RunAsync(stop.Token, selectedBolts: [bolt.Id]);
        if (cancel)
            await run;
        else
            Assert.Equal(down, (await Assert.ThrowsAsync<IoTimeoutException>(() => run)).Input);
        Assert.Equal(0, pickupBus.StartWrites);
        Assert.Equal(0, shootingBus.StartWrites);
        Assert.False(motion.IsMoving);
        Assert.False(work.Completed);
        if (boltHead == FasteningHead.Shooting)
            Assert.Equal(settings.ShootingHead.FasteningZ, motion.Position.Z);
        if (final)
            Assert.Same(preliminary, assembly.PickupBoltResults[bolt.Id]);
        else
        {
            Assert.Empty(assembly.PickupBoltResults);
            Assert.Empty(assembly.ShootingBoltResults);
        }
    }

    [Fact]
    public async Task RestartAtFirstPickupBoltUsesCurrentVacuumWithoutAnotherPickup()
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            FirstFasteningHead = FasteningHead.Pickup,
            PickupPosition = new() { X = 100, Y = 100, Z = 5 },
            SafeZ = 5,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
            DryRunMilliseconds = 30,
        };
        settings.PickupHead.FasteningZ = 10;
        var controllerSettings = new IoBoltHardwareSettings();
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings(), controllerSettings),
            new())
        { AutoResponseEnabled = false };
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var shootingBus = new AdcControllerStub();
        var shooting = CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        using var bus = new AdcControllerStub();
        SimulatePickupContact(bus, io);
        IBoltHead pickup = CreateAdcHead(bus, io, FasteningHead.Pickup, new HantasSettings(), 1, "Virtual", 115200);

        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var layout = new PcbLayout { BoltPoints = [Bolt(1, FasteningHead.Pickup, 10, 10)] };
        var units = new UnitSettings();
        var station = new BoltFasteningStation(shooting,
            pickup,
            io,
            motion, new MotionStatus(motion),
            settings,
            work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = layout } },
            units,
            new BoltFeederUnit(io, new(), units));
        io.SetInputs(
            (InputIo.BoltFasteningHeatSink1Present, true),
            (InputIo.BoltFasteningBackupPlateUp, true),
            (InputIo.BoltFasteningStopperDown, true),
            (InputIo.PickupHeadUp, true),
            (InputIo.ShootingHeadUp, true),
            (InputIo.ShootingHeadDown, false),
            (InputIo.PickupHeadVacuumDetected, true));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var interruptDescent = true;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupTableDown)
                io.SetInputs((InputIo.PickupTableUp, !on), (InputIo.PickupTableDown, on));
            if (output == OutputIo.PickupHeadDown)
            {
                if (on && interruptDescent)
                {
                    io.SetInput(InputIo.PickupHeadUp, false);
                    stop.Cancel();
                    return;
                }
                io.SetInputs((InputIo.PickupHeadUp, !on), (InputIo.PickupHeadDown, on));
            }
            if (output == OutputIo.PickupHeadVacuumPump && !on)
                io.SetInput(InputIo.PickupHeadVacuumDetected, false);
        };
        io.SetInputs((InputIo.PickupTableUp, true), (InputIo.PickupTableDown, false));
        io.SetOutput(OutputIo.PickupHeadVacuumPump, true);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        Assert.Equal(BoltFasteningState.PreparingCarrier, station.NextStep);
        await station.RunAsync(stop.Token);
        interruptDescent = false;
        var interrupted = Assert.Single(assembly.PickupBoltResults).Value;
        Assert.Equal(BoltResultSource.Interrupted, interrupted.Source);
        Assert.Equal(0d, interrupted.ZFeedDistance);
        assembly.ChangeBoltResult(FasteningHead.Pickup, VirtualTestSupport.BoltId(1), null);

        // This recipe has one bolt. Current vacuum confirms a bolt is still on the head.
        units.PickupBoltFeeder = false;
        Assert.Empty(assembly.PickupBoltResults);
        Assert.True(io.GetOutput(OutputIo.PickupHeadDown));
        Assert.Equal(1, bus.StartWrites);
        io.SetInputs((InputIo.PickupHeadDown, true), (InputIo.PickupHeadUp, false));
        var job = work.CurrentJob;
        var clearedBeforeRestart = false;
        var restarted = false;
        motion.PositionChanged += (x, y, z) =>
        {
            if (!restarted)
            {
                if (motion.IsMovingHorizontal)
                {
                    Assert.True(clearedBeforeRestart);
                    Assert.Equal(settings.SafeZ, z);
                    Assert.Equal(StationCylinderState.Up, station.ShootingHeadPosition);
                }
                clearedBeforeRestart |= z == settings.SafeZ;
            }
        };
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupBoltStart && on)
            {
                restarted = true;
            }
        };
        assembly.ResultsChanged += updated =>
        {
            if (updated.PickupBoltResults.ContainsKey(VirtualTestSupport.BoltId(1)))
                finish.Cancel();
        };
        await station.RunAsync(finish.Token);
        Assert.True(clearedBeforeRestart);
        Assert.Same(job, work.CurrentJob);
        Assert.Same(assembly, Assert.Single(work.Assemblies));
        Assert.True(work.CarrierPresent);
        Assert.Equal(
            BoltResultSource.DryRun,
            assembly.PickupBoltResults[VirtualTestSupport.BoltId(1)].Source);
        Assert.True(assembly.PickupBoltResults[VirtualTestSupport.BoltId(1)].Success);
        Assert.Equal(2, bus.StartWrites);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartBeginsAtFirstConfiguredBoltAndChecksVacuumAtThePickupTurn(bool pickupAlreadyLoaded)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            SafeZ = 5,
            DryRunMilliseconds = 30,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
            PickupPosition = new() { X = 100, Y = 100, Z = 10 },
        };
        settings.PickupHead.FasteningZ = 12;
        settings.ShootingHead.FasteningZ = 12;
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var firstStop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        BoltFasteningStation? station = null;
        var starts = new List<Guid>();
        using var bus = new AdcControllerStub
        {
            Started = () =>
            {
                starts.Add(station!.ActiveBolt!.Id);
                if (starts.Count == 2)
                    firstStop.Cancel();

            },
        };
        var head = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        using var pickupBus = new AdcControllerStub { Started = bus.Started };
        var pickup = CreateAdcHead(pickupBus, io, FasteningHead.Pickup, new(), 1, "Pickup", 115200);
        var units = new UnitSettings { PickupBoltFeeder = false, ShootingBoltFeeder = false };
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var layout = new PcbLayout
        {
            BoltPoints = [Bolt(1, FasteningHead.Shooting, 20, 30), Bolt(2, FasteningHead.Shooting, 40, 30),
                Bolt(3, FasteningHead.Pickup, 60, 30),
                new() { Id = VirtualTestSupport.BoltId(4, HeatSinkSlot.HeatSink2), HeatSink = HeatSinkSlot.HeatSink2 }],
            FasteningOrder = [VirtualTestSupport.BoltId(2), VirtualTestSupport.BoltId(4, HeatSinkSlot.HeatSink2),
                VirtualTestSupport.BoltId(1), VirtualTestSupport.BoltId(3)],
        };
        station = new(head, pickup, io, motion, new(motion), settings,
            work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = layout } }, units, new(io, new(), units));
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        await station.RunAsync(firstStop.Token);
        Assert.Equal(new[] { VirtualTestSupport.BoltId(2), VirtualTestSupport.BoltId(1) }, starts);
        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        Assert.Equal(2, assembly.ShootingBoltResults.Count);
        Assert.Equal(BoltResultSource.Interrupted, assembly.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Source);
        assembly.ChangeBoltResult(FasteningHead.Shooting, VirtualTestSupport.BoltId(1), null);
        Assert.Single(assembly.ShootingBoltResults);
        var firstResult = assembly.ShootingBoltResults[VirtualTestSupport.BoltId(2)];

        assembly.ResultsChanged += updated =>
        {
            if (pickupAlreadyLoaded && starts.Count == 4
                && updated.ShootingBoltResults.GetValueOrDefault(VirtualTestSupport.BoltId(1)) is { IsComplete: true })
            {
                io.SetOutput(OutputIo.PickupHeadVacuumPump, true);
                io.SetInput(InputIo.PickupHeadVacuumDetected, true);
            }
        };

        // The next run must ignore the recorded first bolt when choosing where to start.
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupHeadVacuumPump && !on)
                io.SetInput(InputIo.PickupHeadVacuumDetected, false);
        };
        var visitedPickup = false;
        motion.PositionChanged += (x, y, z) =>
        {
            if (x == settings.PickupPosition.X && y == settings.PickupPosition.Y)
            {
                visitedPickup = true;
                Assert.Equal(VirtualTestSupport.BoltId(3), station.ActiveBolt!.Id);
            }
        };
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        work.Changed += () =>
        {
            if (work.Completed)
                finish.Cancel();
        };
        await station.RunAsync(finish.Token);
        Assert.True(work.Completed,
            $"State={station.NextStep}, starts={string.Join(',', starts)}, pickup={station.PickupHeadPosition}, "
            + $"vacuum={io.GetInput(InputIo.PickupHeadVacuumDetected)}, XY={motion.Position}, visitedPickup={visitedPickup}");
        Assert.Equal(new[] { VirtualTestSupport.BoltId(2), VirtualTestSupport.BoltId(1), VirtualTestSupport.BoltId(2), VirtualTestSupport.BoltId(1), VirtualTestSupport.BoltId(3), VirtualTestSupport.BoltId(3) }, starts);
        Assert.NotSame(firstResult, assembly.ShootingBoltResults[VirtualTestSupport.BoltId(2)]);
        Assert.Equal(!pickupAlreadyLoaded, visitedPickup);
        Assert.Single(assembly.PickupBoltResults);
        Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
        using var completedStop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        station.StepChanged += () =>
        {
            if (station.Step is BoltFasteningState.Waiting or BoltFasteningState.PreparingCarrier)
                completedStop.Cancel();
        };
        await station.RunAsync(completedStop.Token);
        Assert.True(work.Completed);
        Assert.Equal(6, starts.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartDoesNotCollectThePreviousBoltResult(bool replaceCarrier)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            SafeZ = 0,
        };
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()),
            new MachineOptions())
        { AutoResponseEnabled = false };
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new VirtualAdcBus();
        using var shootingBus = new VirtualAdcBus();
        var pickupHead = CreateAdcHead(bus, io, FasteningHead.Pickup, new HantasSettings(), 1, "Virtual", 115200);

        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var layout = new PcbLayout
        {
            BoltPoints = [Bolt(1, FasteningHead.Pickup, 0, 0)],
        };
        var station = new BoltFasteningStation(CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new HantasSettings(), 2, "Virtual", 115200),
            pickupHead,
            io,
            motion, new MotionStatus(motion),
            settings,
            work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = layout } },
            new(),
            new BoltFeederUnit(io, new(), new()));
        VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        io.SetInput(InputIo.BoltFasteningBackupPlateUp, true);
        io.SetInput(InputIo.BoltFasteningStopperDown, true);
        io.SetInput(InputIo.BoltFasteningStopperUp, false);
        io.SetInput(InputIo.PickupHeadUp, true);
        io.SetInput(InputIo.ShootingHeadUp, true);
        io.SetInput(InputIo.ShootingHeadDown, false);
        io.SetInput(InputIo.PickupHeadVacuumDetected, true);
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupTableDown)
                io.SetInputs((InputIo.PickupTableUp, !on), (InputIo.PickupTableDown, on));
            if (output == OutputIo.PickupHeadDown)
                io.SetInputs((InputIo.PickupHeadUp, !on), (InputIo.PickupHeadDown, on));
            if (output == OutputIo.PickupHeadVacuumPump && !on)
                io.SetInput(InputIo.PickupHeadVacuumDetected, false);
        };
        io.SetInputs((InputIo.PickupTableUp, true), (InputIo.PickupTableDown, false));
        io.SetOutput(OutputIo.PickupHeadVacuumPump, true);
        var originalAssembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        Assert.Equal(BoltFasteningState.PreparingCarrier, station.NextStep);

        var responseError = new IOException("Completed fastening response lost.");
        var loseResult = true;
        var starts = 0;
        using var resumedStop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bus.FrameTransferred += (direction, frame) =>
        {
            if (direction == AdcFrameDirection.Receive
                && frame[1] == (byte)AdcFunctionCode.ReadInputRegisters
                && frame[2] == AdcFasteningResult.RegisterCount * 2
                && BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(3)) != 0
                && loseResult)
            {
                loseResult = false;
                throw responseError;
            }

        };
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupBoltStart && on)
                starts++;
        };
        bus.SetNextFasteningResult(1, AdcEventStatus.FasteningNg);
        using var firstStop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Same(responseError, await Assert.ThrowsAsync<IOException>(
            () => station.RunAsync(firstStop.Token)));
        var interrupted = Assert.Single(originalAssembly.PickupBoltResults).Value;
        Assert.Equal(BoltResultSource.Interrupted, interrupted.Source);
        Assert.False((await ((IAdcBus)bus).ReadControllerStatusAsync(1)).Status!.Running);

        if (replaceCarrier)
        {
            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, false);
            station.Station.ClearJob();
            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        }
        else
        {
            originalAssembly.ChangeBoltResult(FasteningHead.Pickup, VirtualTestSupport.BoltId(1), null);
            io.SetInput(InputIo.ShootingHeadDown, false);
            io.SetInput(InputIo.ShootingHeadUp, true);
            Assert.Equal(BoltFasteningState.PreparingCarrier, station.NextStep);
            Assert.Null(station.ActiveBolt);
        }

        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.ResultsChanged += updated =>
        {
            if (updated.PickupBoltResults.ContainsKey(VirtualTestSupport.BoltId(1)))
                resumedStop.Cancel();
        };
        io.SetOutput(OutputIo.PickupHeadVacuumPump, true);
        io.SetInput(InputIo.PickupHeadVacuumDetected, true);
        await station.RunAsync(resumedStop.Token);
        Assert.True(assembly.PickupBoltResults[VirtualTestSupport.BoltId(1)].Success);
        Assert.Equal(2, starts);
        if (replaceCarrier)
        {
            Assert.NotSame(originalAssembly, assembly);
            Assert.Same(interrupted, Assert.Single(originalAssembly.PickupBoltResults).Value);
        }
        else
        {
            Assert.Single(assembly.PickupBoltResults);
        }
    }

    [Theory]
    [InlineData(false, false, FasteningHead.Shooting)]
    [InlineData(true, false, FasteningHead.Shooting)]
    [InlineData(true, true, FasteningHead.Shooting)]
    [InlineData(false, false, FasteningHead.Pickup)]
    public async Task StartupStandbyStopsDuringZRetractionAndRestartsThroughZeroBeforeXy(
        bool carrierSeated, bool selectedTest, FasteningHead firstHead)
    {
        var settings = new BoltFasteningSettings
        {
            FirstFasteningHead = firstHead,
            PickupPosition = new() { X = 30, Y = 40, Z = 10 },
            SafeZ = 5,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 100 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        var head = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        var recipes = new RecipeManager(OpenMachineStore(), new())
        {
            Current = { Pcb = new() { BoltPoints = [Bolt(1, FasteningHead.Shooting, 10, 20)] } },
        };
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings,
            VirtualTestSupport.CreateFasteningBackup(io), recipes, new(),
            new BoltFeederUnit(io, new(), new()));
        io.Initialize();
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        if (carrierSeated)
        {
            SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
            await station.Station.SeatAsync(CancellationToken.None);
        }
        await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PickupTableDown, true);
        await motion.MoveAxisAsync(MotionAxis.Z, 20, 20_000);
        Guid[]? selectedBolts = selectedTest ? [VirtualTestSupport.BoltId(1)] : null;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        void StopDuringRetraction(double x, double y, double z)
        {
            if (z < 20)
                stop.Cancel();
        }
        motion.PositionChanged += StopDuringRetraction;
        try
        {
            await station.RunAsync(stop.Token, selectedBolts: selectedBolts);
            Assert.True(stop.IsCancellationRequested);
            Assert.Equal((0d, 0d), (motion.Position.X, motion.Position.Y));
            Assert.False(motion.IsMoving);
        }
        finally
        {
            motion.PositionChanged -= StopDuringRetraction;
        }

        var xyAtZero = false;
        var loweredAfterXy = false;
        using var restartedStop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        station.StepChanged += () =>
        {
            if (firstHead == FasteningHead.Pickup && station.Step is BoltFasteningState.Waiting)
                restartedStop.Cancel();
        };
        motion.PositionChanged += (x, y, z) =>
        {
            if (motion.IsMovingHorizontal)
            {
                Assert.Equal(0, z);
                xyAtZero = true;
            }
            else if (motion.IsMoving && xyAtZero)
            {
                Assert.Equal((10d, 20d), (x, y));
                loweredAfterXy = true;
                if (z == settings.SafeZ)
                    restartedStop.Cancel();
            }
        };
        await station.RunAsync(restartedStop.Token, selectedBolts: selectedBolts);
        Assert.True(xyAtZero);
        Assert.Equal(firstHead == FasteningHead.Shooting, loweredAfterXy);
        Assert.Equal(firstHead == FasteningHead.Shooting ? (10d, 20d, 5d) : (30d, 40d, 0d), motion.Position);
        Assert.False(motion.IsMoving);
        Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        Assert.All(station.Station.Assemblies, assembly => Assert.Empty(assembly.ShootingBoltResults));
    }

    [Theory]
    [InlineData(FasteningHead.Shooting)]
    [InlineData(FasteningHead.Pickup)]
    public async Task FasteningKeepsPcbOrderAndPickupTableClearance(FasteningHead firstHead)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            FirstFasteningHead = firstHead,
            ShootingArrivalDelaySeconds = 0.05,
            DryRunMilliseconds = 30,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
            SafeZ = 5,
            PickupPosition = new() { X = 100, Y = 50, Z = 10 },
        };
        settings.ShootingHead.FasteningZ = 12;
        settings.PickupHead.FasteningZ = 16;
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        using var motion = new VirtualMotionService(settings.Motion, operationCancellation: new());
        using var bus = new VirtualAdcBus();
        using var shootingBus = new VirtualAdcBus();

        var layout = new PcbLayout
        {
            BoltPoints = [
                new() { Id = VirtualTestSupport.BoltId(1), Head = FasteningHead.Shooting, X = 110, Y = 220, FasteningX = 280, FasteningY = 410 },
                new() { Id = VirtualTestSupport.BoltId(2), Head = FasteningHead.Pickup, X = 115, Y = 225, FasteningX = -25, FasteningY = 235 },
                new() { Id = VirtualTestSupport.BoltId(1, HeatSinkSlot.HeatSink2), HeatSink = HeatSinkSlot.HeatSink2, Head = FasteningHead.Shooting, X = 120, Y = 230, FasteningX = 270, FasteningY = 420 },
                new() { Id = VirtualTestSupport.BoltId(2, HeatSinkSlot.HeatSink2), HeatSink = HeatSinkSlot.HeatSink2, Head = FasteningHead.Pickup, X = 125, Y = 235, FasteningX = -15, FasteningY = 225 },
            ],
            FasteningOrder = [VirtualTestSupport.BoltId(1, HeatSinkSlot.HeatSink2), VirtualTestSupport.BoltId(1),
                VirtualTestSupport.BoltId(2, HeatSinkSlot.HeatSink2), VirtualTestSupport.BoltId(2)],
        };
        var work = VirtualTestSupport.CreateFasteningBackup(io, seated: false);
        var station = new BoltFasteningStation(CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new HantasSettings(), 2, "Virtual", 115200),
            CreateAdcHead(bus, io, FasteningHead.Pickup, new HantasSettings(), 1, "Virtual", 115200),
            io,
            motion, new MotionStatus(motion),
            settings,
            work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = layout } },
            new() { PickupBoltFeeder = false, ShootingBoltFeeder = false },
            new BoltFeederUnit(io, new(), new() { PickupBoltFeeder = false, ShootingBoltFeeder = false }));
        io.Initialize();
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PickupTableDown, true, CancellationToken.None);
        await motion.MoveAxisAsync(MotionAxis.Z, 20, settings.Motion.ZSpeed);
        await shootingBus.WriteRegisterAsync(2, (ushort)AdcRemoteRegister.Preset, 4);
        await bus.WriteRegisterAsync(1, (ushort)AdcRemoteRegister.Preset, 5);
        var presets = new List<(byte Head, ushort Preset)>();
        var starts = new List<(byte Head, double X, double Y, double Z)>();
        var pickups = 0;
        var tableDescents = 0;
        io.OutputChanged += (output, on) =>
        {
            if (!on)
                return;
            if (output is OutputIo.PickupBoltPreset1 or OutputIo.ShootingBoltPreset1)
                presets.Add(((byte)(output == OutputIo.PickupBoltPreset1 ? 1 : 2), 1));
            if (output == OutputIo.PickupBoltPreset2)
                presets.Add((1, 2));
            if (output is not (OutputIo.PickupBoltStart or OutputIo.ShootingBoltStart))
                return;
            var head = (byte)(output == OutputIo.PickupBoltStart ? 1 : 2);
            var position = motion.Position;
            starts.Add((head, position.X, position.Y, position.Z));
            Assert.Equal(head == 2 ? StationCylinderState.Up : StationCylinderState.Down, station.PickupTablePosition);
        };
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupTableDown && on)
            {
                tableDescents++;
                var target = station.ActiveStage == BoltFasteningStage.Preliminary
                    ? settings.PickupPosition : settings.GetBoltPosition(station.ActiveBolt!);
                Assert.Equal((target.X, target.Y, settings.SafeZ), motion.Position);
                Assert.False(motion.IsMoving);
            }
            if (output == OutputIo.PickupHeadVacuumPump && on)
            {
                pickups++;
            }

        };
        var standbyPosition = firstHead == FasteningHead.Shooting ? (280d, 410d, 5d) : (100d, 50d, 0d);
        var startupXyMoved = false;
        motion.PositionChanged += (_, _, z) =>
        {
            if (motion.IsMovingHorizontal)
            {
                var startup = starts.Count == 0 && station.ActiveBolt is null;
                startupXyMoved |= startup;
                var expectedZ = station.ActiveBolt is null ? 0 : settings.SafeZ;
                Assert.Equal(expectedZ, z);
                Assert.True(station.IsHorizontalMoveAllowed);
                if (station.ActiveStage == BoltFasteningStage.Single || station.ActiveBolt is null)
                    Assert.Equal(StationCylinderState.Up, station.PickupTablePosition);
            }
            if (firstHead == FasteningHead.Pickup && startupXyMoved && !work.CarrierSeated)
                Assert.Equal(0, z);
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = station.RunAsync(stop.Token);
        try
        {
            Assert.True(await WaitUntilAsync(
                () => station.Step is BoltFasteningState.Waiting, TimeSpan.FromSeconds(2)));
            Assert.Equal(standbyPosition, motion.Position);
            Assert.True(startupXyMoved);
            Assert.Empty(starts);
            Assert.Equal(StationCylinderState.Up, station.PickupTablePosition);
            io.SetInputs(
                (InputIo.BoltFasteningHeatSink1Present, true),
                (InputIo.BoltFasteningHeatSink2Present, true));
            Assert.True(await WaitUntilAsync(
                () => station.Step is BoltFasteningState.Waiting, TimeSpan.FromSeconds(1)));
            Assert.Empty(starts); // No descent while the carrier is still on the belt.
            Assert.Equal(standbyPosition, motion.Position);
            await work.SeatAsync(CancellationToken.None);
            Assert.True(await WaitUntilAsync(() => work.Completed || run.IsCompleted, TimeSpan.FromSeconds(8)));
            Assert.True(work.Completed, run.Exception?.ToString() ?? station.NextStep.ToString());
            Assert.Equal((standbyPosition.Item1, standbyPosition.Item2, 0d), motion.Position);
            Assert.Equal(StationCylinderState.Up, station.PickupTablePosition);
            var expected = firstHead == FasteningHead.Shooting
                ? new (byte Head, double X, double Y, double Z)[] {
                    (2, 280, 410, 12), (2, 270, 420, 12), (1, -25, 235, 12), (1, -15, 225, 12),
                    (1, -15, 225, 16), (1, -25, 235, 16),
                }
                : [(1, -25, 235, 12), (1, -15, 225, 12),
                    (1, -15, 225, 16), (1, -25, 235, 16),
                    (2, 280, 410, 12), (2, 270, 420, 12)];
            Assert.Equal(expected, starts);
            // Matching preset outputs are retained; each operation still checks current preset/READY feedback.
            Assert.Equal(firstHead == FasteningHead.Shooting
                ? new (byte, ushort)[] { (2, 1), (1, 2), (1, 1) } : [(1, 2), (1, 1), (2, 1)], presets);
            Assert.Equal(0, pickups); // Feeder OFF preserves pickup travel without vacuum ON.
            Assert.Equal(1, tableDescents);
            Assert.All(work.Assemblies, assembly =>
            {
                var final = Assert.Single(assembly.PickupBoltResults).Value;
                Assert.Equal(BoltFasteningStage.Final, final.Stage);
                Assert.Equal(BoltResultSource.DryRun, final.Source);
                Assert.True(final.IsComplete);
                var preliminary = final.PreliminaryResult!;
                Assert.Equal(BoltResultSource.DryRun, preliminary.Source);
                Assert.False(preliminary.IsComplete);
            });
            Assert.True(await WaitUntilAsync(
                () => station.Step is BoltFasteningState.Waiting, TimeSpan.FromSeconds(2)));
            Assert.Equal((standbyPosition.Item1, standbyPosition.Item2, 0d), motion.Position);
            Assert.Equal(StationCylinderState.Up, station.PickupTablePosition);
        }
        finally
        {
            stop.Cancel();
            await run;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StoppingFasteningDistinguishesApproachFromStartedBolt(bool duringFastening, bool duringFeed)
    {
        var settings = new BoltFasteningSettings
        {
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = duringFastening ? 20_000 : 20 },
            SafeZ = 5,
            ShootingHead = new() { FasteningZ = 12 },
        };
        var units = new UnitSettings { PickupBoltFeeder = false, ShootingBoltFeeder = false };
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub { SuppressCompletion = duringFeed };
        var head = CreateAdcHead(bus, io, FasteningHead.Shooting, new(), 1, "Virtual", 115200);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var bolt = Bolt(1, FasteningHead.Shooting, 20, 30);
        bolt.FeedDistance = duringFeed ? 2 : 0;
        bolt.FeedSeconds = 2;
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, new BoltFeederUnit(io, new(), units));
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stoppedDuringApproach = false;
        motion.PositionChanged += (x, y, z) =>
        {
            if (duringFeed && io.GetOutput(OutputIo.ShootingBoltStart) && z > settings.ShootingHead.FasteningZ + 0.05)
                stop.Cancel();
            if (!duringFastening && x == bolt.FasteningX && y == bolt.FasteningY && z > settings.SafeZ + 0.05)
            {
                stoppedDuringApproach = true;
                stop.Cancel();
            }
        };
        io.OutputChanged += (output, on) =>
        {
            if (duringFastening && !duringFeed && output == OutputIo.ShootingBoltStart && on)
                stop.Cancel();
        };

        await station.RunAsync(stop.Token);

        Assert.Equal(!duringFastening, stoppedDuringApproach);
        if (!duringFastening)
            Assert.InRange(motion.Position.Z, settings.SafeZ + 0.05, settings.ShootingHead.FasteningZ - 0.05);
        Assert.Equal(duringFastening ? 1 : 0, bus.StartWrites);
        Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
        Assert.Equal(!duringFastening, station.IsHorizontalMoveAllowed);
        Assert.False(motion.IsMoving);
        Assert.False(work.Completed);
        if (duringFastening)
        {
            var assembly = work.GetAssembly(bolt.HeatSink);
            var result = Assert.Single(assembly.ShootingBoltResults).Value;
            Assert.Equal(BoltResultSource.Interrupted, result.Source);
            Assert.Equal(motion.Position.Z - settings.ShootingHead.FasteningZ, result.ZFeedDistance!.Value, 3);
            if (duringFeed)
                Assert.InRange(result.ZFeedDistance.Value, 0.05, bolt.FeedDistance - 0.05);
            Assert.False(result.IsComplete);
            Assert.Null(result.Torque);
            Assert.Equal(AssemblyResult.Pending, assembly.FasteningResult);
            Assert.False(station.IsFasteningRecorded);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => station.RunAsync(selectedBolts: [bolt.Id]));
            Assert.Contains("Remove interrupted bolts", error.Message);
            Assert.Equal(1, bus.StartWrites);
        }
        else
            Assert.All(work.Assemblies, assembly => Assert.Empty(assembly.ShootingBoltResults));
    }

    [Theory]
    [InlineData(0, 1, false, false)]
    [InlineData(0, 0, false, false)]
    [InlineData(2, 3, false, false)]
    [InlineData(2, 0, false, false)]
    [InlineData(3, 0, true, false)]
    [InlineData(3, 0, false, true)]
    public async Task PickupChecksVacuumAfterReturningToSafeZ(
        int retryCount, int successfulAttempt, bool cancelDuringRetry, bool cancelDuringVacuumDelay)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            PickupRetryCount = retryCount,
            PickupVacuumDelayMilliseconds = cancelDuringVacuumDelay ? 5_000 : 40,
            SafeZ = 5,
            PickupPosition = new() { X = 10, Y = 10, Z = 10 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        settings.PickupHead.FasteningZ = 16;
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()),
            new() { TimeoutMilliseconds = 10_000 });
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        var pickup = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var units = new UnitSettings();
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var log = new ApplicationLog();
        using var factory = log.CreateLoggerFactory();
        var station = new BoltFasteningStation(pickup, pickup, io, motion, new MotionStatus(motion), settings,
            work,
            new RecipeManager(OpenMachineStore(), new())
            {
                Current = { Pcb = new() { BoltPoints = [Bolt(1, FasteningHead.Pickup, 20, 30)] } },
            }, units,
            new BoltFeederUnit(io, new(), units), factory.CreateLogger<BoltFasteningStation>());
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        io.SetInput(InputIo.PickupFeederBoltDetected, true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var vacuumRequested = false;
        var vacuumStarted = 0L;
        var vacuumRequests = 0;
        var failedPickups = 0;
        var pickupAttempts = 0;
        var confirmedAfterLift = false;
        var previousZ = motion.Position.Z;
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupHeadVacuumPump)
            {
                if (on)
                {
                    Assert.Equal(settings.PickupPosition.Z, motion.Position.Z);
                    Assert.False(io.GetOutput(OutputIo.PickupHeadDown));
                    Assert.Equal(pickupAttempts, ++vacuumRequests);
                    vacuumStarted = Stopwatch.GetTimestamp();
                    // A signal at the feeder is not proof that the bolt stayed on the lifted head.
                    io.SetInput(InputIo.PickupHeadVacuumDetected, true);
                    if (cancelDuringVacuumDelay)
                        stop.CancelAfter(20);
                }
                else if (vacuumRequested && !confirmedAfterLift)
                {
                    Assert.Equal(settings.SafeZ, motion.Position.Z);
                    Assert.False(io.GetInput(InputIo.PickupHeadVacuumDetected));
                    failedPickups++;
                }
                vacuumRequested = on;
            }
            if (output == OutputIo.PickupBoltStart && on
                && motion.Position.X == 20 && motion.Position.Y == 30)
                stop.Cancel();
        };
        motion.PositionChanged += (x, y, z) =>
        {
            if (x == settings.PickupPosition.X && y == settings.PickupPosition.Y
                && z == settings.PickupPosition.Z && previousZ != z)
            {
                Assert.False(io.GetOutput(OutputIo.PickupHeadVacuumPump));
                pickupAttempts++;
                if (cancelDuringRetry && pickupAttempts == 2)
                    stop.Cancel();
            }
            if (vacuumRequested && previousZ == settings.PickupPosition.Z && z < previousZ)
                Assert.True(Stopwatch.GetElapsedTime(vacuumStarted).TotalMilliseconds
                    >= settings.PickupVacuumDelayMilliseconds - 5);
            previousZ = z;
            if (!confirmedAfterLift && vacuumRequested && z < settings.PickupPosition.Z)
            {
                confirmedAfterLift = z == settings.SafeZ && pickupAttempts == successfulAttempt;
                io.SetInput(InputIo.PickupHeadVacuumDetected, confirmedAfterLift);
            }
        };
        var run = station.RunAsync(stop.Token);
        try
        {
            // Each missed pickup must retry immediately, without the 10-second I/O wait.
            if (successfulAttempt > 0)
            {
                await run.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.Equal(successfulAttempt, pickupAttempts);
                Assert.Equal(successfulAttempt, vacuumRequests);
                Assert.Equal(successfulAttempt - 1, failedPickups);
                Assert.Equal(successfulAttempt + 1, bus.StartWrites);
                Assert.Equal(settings.SafeZ, motion.Position.Z);
                var timings = log.Snapshot().Select(entry => entry.Message).ToArray();
                Assert.Equal(successfulAttempt, timings.Count(message => message.Contains("IPM pickup attempt=")));
                Assert.Contains(timings, message => message.Contains("supply wait=")
                    && message.Contains("vacuum wait=") && message.Contains("lift/rotation Z="));
                Assert.Contains(timings, message => message.Contains("pickup move,")
                    && message.Contains("XY=(10, 10)") && message.Contains("Z=10"));
                Assert.Contains(timings, message => message.Contains("pickup XY=(20, 30)"));
            }
            else if (cancelDuringRetry)
            {
                await run.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.Equal(2, pickupAttempts);
                Assert.Equal(1, vacuumRequests);
                Assert.Equal(1, failedPickups);
                Assert.Equal(1, bus.StartWrites);
                Assert.False(io.GetOutput(OutputIo.PickupHeadDown));
            }
            else if (cancelDuringVacuumDelay)
            {
                await run.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.Equal(1, pickupAttempts);
                Assert.Equal(1, vacuumRequests);
                Assert.Equal(0, failedPickups);
                Assert.Equal(settings.PickupPosition.Z, motion.Position.Z);
                Assert.Equal(0, bus.StartWrites);
            }
            else
            {
                var error = await Assert.ThrowsAsync<MaintenanceStopException>(
                    () => run.WaitAsync(TimeSpan.FromSeconds(4)));
                Assert.Contains("vacuum", error.Message);
                Assert.Equal(retryCount + 1, pickupAttempts);
                Assert.Equal(pickupAttempts, vacuumRequests);
                Assert.Equal(pickupAttempts, failedPickups);
                Assert.False(io.GetOutput(OutputIo.PickupHeadVacuumPump));
                Assert.Equal((10, 10, settings.SafeZ), motion.Position);
                Assert.Equal(pickupAttempts, bus.StartWrites);
            }
            Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        }
        finally
        {
            stop.Cancel();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public async Task MaintenanceRetractionPreservesSupplyAndCleanupFailures(
        bool failCleanup, bool failBothHeads = false)
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            SafeZ = 5,
            PickupPosition = new() { X = 10, Y = 10, Z = 10 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var feeder = new BoltFeederUnit(io, new() { PickupTimeoutMilliseconds = 0 }, units);
        var supplyFailure = await Assert.ThrowsAsync<IoTimeoutException>(() => feeder.RunAsync());
        var stationIo = new WriteNotifyingIo(io);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var station = new BoltFasteningStation(head, head, stationIo, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new())
            {
                Current = { Pcb = new() { BoltPoints = [Bolt(1, FasteningHead.Pickup, 20, 30)] } },
            }, units, feeder);
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var maintenanceStarted = false;
        var retractionFailure = new IOException("Maintenance head retraction failed.");
        var shootingRetractionFailure = new IOException("Maintenance shooting head retraction failed.");
        var cleanupFailure = new IOException("Shooting output OFF failed after maintenance retraction.");
        var escapeOff = false;
        station.StepChanged += () => maintenanceStarted |= station.Step is BoltFasteningState.Fastening;
        stationIo.OutputChanged += (output, on) =>
        {
            if (!maintenanceStarted || on)
                return;
            if (output == OutputIo.PickupHeadDown)
                throw retractionFailure;
            if (output == OutputIo.ShootingHeadDown && failBothHeads)
                throw shootingRetractionFailure;
            if (output == OutputIo.ShootBolt && failCleanup)
                throw cleanupFailure;
            if (output == OutputIo.ShootingEscapeForward)
                escapeOff = true;
        };

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var error = await Assert.ThrowsAsync<AggregateException>(() => station.RunAsync(stop.Token));
        var failures = error.Flatten().InnerExceptions;
        var maintenance = Assert.Single(failures.OfType<MaintenanceStopException>());
        Assert.Same(supplyFailure, maintenance.InnerException);
        Assert.Contains(retractionFailure, failures);
        Assert.Equal(2 + (failCleanup ? 1 : 0) + (failBothHeads ? 1 : 0), failures.Count);
        if (failBothHeads)
            Assert.Contains(shootingRetractionFailure, failures);
        if (failCleanup)
            Assert.Contains(cleanupFailure, failures);
        Assert.True(escapeOff);
        Assert.False(station.IsRunning);
        Assert.False(work.Completed);
        Assert.Equal(0, bus.StartWrites);
    }

    [Fact]
    public async Task PickupAlarmDuringApproachCannotBeBypassedByRecoveredDetection()
    {
        var settings = new BoltFasteningSettings
        {
            PickupPreliminaryZ = 12,
            SafeZ = 5,
            PickupPosition = new() { X = 10, Y = 10, Z = 10 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()), new());
        io.Initialize();
        io.SetInput(InputIo.PickupFeederBoltDetected, true);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new AdcControllerStub();
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var units = new UnitSettings { ShootingBoltFeeder = false };
        var feeder = new BoltFeederUnit(io, new() { PickupTimeoutMilliseconds = 0 }, units);
        var work = VirtualTestSupport.CreateFasteningBackup(io);
        var bolt = Bolt(1, FasteningHead.Pickup, 20, 30);
        var station = new BoltFasteningStation(head, head, io, motion, new(motion), settings, work,
            new RecipeManager(OpenMachineStore(), new()) { Current = { Pcb = new() { BoltPoints = [bolt] } } },
            units, feeder);
        SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Task? feederRun = null;
        motion.PositionChanged += (x, y, z) =>
        {
            if (feederRun is not null || x != settings.PickupPosition.X || y != settings.PickupPosition.Y
                || z != settings.PickupPosition.Z)
                return;
            io.SetInput(InputIo.PickupFeederBoltDetected, false);
            feederRun = feeder.RunAsync(stop.Token);
            Assert.True(feederRun.IsFaulted);
            // Supply returns after approach, but its latched alarm still prevents pickup.
            io.SetInput(InputIo.PickupFeederBoltDetected, true);
        };
        io.OutputChanged += (output, on) =>
        {
            if (output == OutputIo.PickupHeadVacuumPump)
                io.SetInput(InputIo.PickupHeadVacuumDetected, on);
        };

        var failure = await Assert.ThrowsAsync<MaintenanceStopException>(
            () => station.RunAsync(stop.Token, selectedBolts: [bolt.Id]));

        Assert.NotNull(feederRun);
        Assert.Same(feederRun.Exception!.InnerException, failure.InnerException);
        Assert.Equal((10, 10, settings.SafeZ), motion.Position);
        Assert.True(station.IsHorizontalMoveAllowed);
        Assert.False(work.Completed);
        Assert.Empty(Assert.Single(work.Assemblies).PickupBoltResults);
        Assert.False(io.GetOutput(OutputIo.PickupHeadVacuumPump));
        Assert.Equal(0, bus.StartWrites);
    }

    [Theory]
    [InlineData(FasteningHead.Pickup)]
    [InlineData(FasteningHead.Shooting)]
    public async Task FeederWaitRechecksSupplyFeedbackBeforeNextOperation(FasteningHead head)
    {
        var settings = new BoltFasteningSettings();
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings(), new BoltFeederHardwareSettings()), new());
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        var boltHead = CreateAdcHead(bus, io, head, new(), 1, "Virtual", 115200);
        var station = CreateFastening(boltHead, boltHead, io, motion, settings);
        var input = head == FasteningHead.Pickup
            ? InputIo.PickupFeederBoltDetected : InputIo.ShootingFeederBoltDetected;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var scheduler = new ConcurrentExclusiveSchedulerPair();
        try
        {
            await Task.Factory.StartNew(async () =>
            {
                var waiting = station.WaitForBoltSupplyAsync(head, stop.Token);
                io.SetInput(input, true);
                io.SetInput(input, false);
                await Task.Yield();
                Assert.False(waiting.IsCompleted);

                io.SetInput(input, true);
                await waiting;
                io.SetInput(input, false);
                waiting = station.WaitForBoltSupplyAsync(head, stop.Token);
                Assert.False(waiting.IsCompleted);
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            }, CancellationToken.None, TaskCreationOptions.None, scheduler.ExclusiveScheduler).Unwrap();
        }
        finally
        {
            stop.Cancel();
            scheduler.Complete();
            await scheduler.Completion;
        }
    }

    [Theory]
    [InlineData(FasteningHead.Pickup)]
    [InlineData(FasteningHead.Shooting)]
    [InlineData(FasteningHead.Pickup, true)]
    [InlineData(FasteningHead.Shooting, false, true)]
    [InlineData(FasteningHead.Pickup, false, false, true)]
    [InlineData(FasteningHead.Shooting, false, false, false, true)]
    [InlineData(FasteningHead.Shooting, false, false, false, false, true)]
    public async Task TeachingBoltMoveUsesCommonSafeZBeforeXyAndFasteningZ(
        FasteningHead head,
        bool stopAtTable = false,
        bool conflictingTableFeedback = false,
        bool loseTableDuringXy = false,
        bool loseTableDuringFasteningZ = false,
        bool loseHeadDuringFasteningZ = false)
    {
        var settings = new BoltFasteningSettings
        {
            SafeZ = 5,
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = loseTableDuringFasteningZ || loseHeadDuringFasteningZ ? 50 : 20_000 },
        };
        settings.PickupHead.FasteningZ = 16;
        settings.ShootingHead.FasteningZ = 12;
        var bolt = Bolt(1, head, 20, 30);
        var point = new TeachingPosition(TeachingTarget.BoltPosition, MotionGroup.BoltFastening,
            TeachMode.XYOnly, bolt.IsFasteningPositionDefined) { Bolt = bolt };
        var destination = settings.GetBoltPosition(bolt);
        var headSettings = head == FasteningHead.Pickup ? settings.PickupHead : settings.ShootingHead;
        Assert.Equal(headSettings.FasteningZ, destination.Z);
        var tableDown = head == FasteningHead.Pickup;
        var io = new VirtualIoService(
            Outputs(new BoltFasteningHardwareSettings(), new BoltFasteningStationHardwareSettings()),
            new() { TimeoutMilliseconds = conflictingTableFeedback ? 250 : 2_000 })
        { AutoResponseEnabled = false };
        io.SetOutput(OutputIo.PickupTableDown, !tableDown);
        io.SetInputs(
            (InputIo.PickupTableUp, tableDown), (InputIo.PickupTableDown, !tableDown),
            (InputIo.PickupHeadUp, true), (InputIo.PickupHeadDown, false),
            (InputIo.ShootingHeadUp, true), (InputIo.ShootingHeadDown, false));
        using var motion = new VirtualMotionService(settings.Motion, new());
        using var bus = new VirtualAdcBus();
        using var shootingBus = new VirtualAdcBus();
        var station = CreateFastening(
            CreateAdcHead(shootingBus, io, FasteningHead.Shooting, new(), 2, "Virtual", 115200), CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200), io, motion, settings);
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        await motion.MoveAxisAsync(MotionAxis.Z, 9, 20_000);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var tableCommand = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steps = new List<string>();
        motion.MovingChanged += moving =>
        {
            if (!moving)
                return;
            steps.Add(motion.IsMovingHorizontal ? "XY" : "Z");
            if (motion.IsMovingHorizontal)
            {
                Assert.Equal(settings.SafeZ, motion.Position.Z);
                Assert.Equal(StationCylinderState.Up, station.PickupTablePosition);
            }
        };
        motion.PositionChanged += (x, y, z) =>
        {
            if (loseTableDuringXy && motion.IsMovingHorizontal)
                io.SetInputs((InputIo.PickupTableUp, false), (InputIo.PickupTableDown, false));
            if (!motion.IsMovingHorizontal
                && x == destination.X && y == destination.Y && z > settings.SafeZ + 0.05)
            {
                if (loseTableDuringFasteningZ)
                    io.SetInputs((InputIo.PickupTableUp, false), (InputIo.PickupTableDown, false));
                if (loseHeadDuringFasteningZ)
                    io.SetInput(InputIo.ShootingHeadUp, false);
            }
        };
        var tableChangePosition = tableDown ? (destination.X, destination.Y, settings.SafeZ) : (0d, 0d, settings.SafeZ);
        io.OutputChanged += (output, on) =>
        {
            Assert.Equal(OutputIo.PickupTableDown, output);
            Assert.Equal(tableDown, on);
            Assert.Equal(tableChangePosition, motion.Position);
            steps.Add("Table");
            tableCommand.TrySetResult();
        };

        var move = station.MoveToTeachingPositionAsync(point, destination, stop.Token);
        if (loseTableDuringXy && tableDown)
        {
            await Assert.ThrowsAsync<MotionInterlockException>(() => move);
            Assert.False(tableCommand.Task.IsCompleted);
            Assert.False(motion.IsMoving);
            Assert.Equal(settings.SafeZ, motion.Position.Z);
            return;
        }
        await tableCommand.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(move.IsCompleted);
        Assert.Equal(tableDown ? new[] { "Z", "XY", "Table" } : ["Z", "Table"], steps);
        Assert.Equal(tableChangePosition, motion.Position);
        if (stopAtTable)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move);
            Assert.Equal(tableChangePosition, motion.Position);
        }
        else if (conflictingTableFeedback)
        {
            io.SetInputs((InputIo.PickupTableUp, true), (InputIo.PickupTableDown, true));
            await Assert.ThrowsAsync<IoTimeoutException>(() => move);
            Assert.Equal(tableChangePosition, motion.Position);
        }
        else
        {
            io.SetInputs((InputIo.PickupTableUp, !tableDown), (InputIo.PickupTableDown, tableDown));
            if (loseTableDuringXy || loseTableDuringFasteningZ || loseHeadDuringFasteningZ)
            {
                await Assert.ThrowsAsync<MotionInterlockException>(() => move);
                if (loseTableDuringFasteningZ || loseHeadDuringFasteningZ)
                {
                    Assert.Equal(destination.X, motion.Position.X);
                    Assert.Equal(destination.Y, motion.Position.Y);
                    Assert.InRange(motion.Position.Z, settings.SafeZ, destination.Z - 0.05);
                }
                else
                {
                    Assert.InRange(motion.Position.X, 0, destination.X - 0.05);
                    Assert.InRange(motion.Position.Y, 0, destination.Y - 0.05);
                    Assert.Equal(settings.SafeZ, motion.Position.Z);
                }
            }
            else
            {
                await move;
                Assert.Equal(tableDown ? new[] { "Z", "XY", "Table", "Z" } : ["Z", "Table", "XY", "Z"], steps);
                Assert.Equal((destination.X, destination.Y, destination.Z), motion.Position);
            }
        }
        Assert.Equal((destination.X, destination.Y, destination.Z), (settings.GetBoltPosition(bolt).X, settings.GetBoltPosition(bolt).Y, settings.GetBoltPosition(bolt).Z));
        Assert.Equal(!loseHeadDuringFasteningZ, station.IsHorizontalMoveAllowed);
        Assert.False(motion.IsMoving);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TeachingPickupBoltKeepsLoweredTableAndChecksItsOutputAtXy(bool downOutput)
    {
        var settings = new BoltFasteningSettings
        {
            SafeZ = 5, PickupHead = new() { FasteningZ = 16 },
            Motion = new() { HorizontalSpeed = 20_000, ZSpeed = 20_000 },
        };
        var io = new VirtualIoService(Outputs(new BoltFasteningHardwareSettings()), new()) { AutoResponseEnabled = false };
        io.SetOutput(OutputIo.PickupTableDown, downOutput);
        io.SetInputs((InputIo.PickupTableUp, false), (InputIo.PickupTableDown, true));
        var observedIo = new WriteNotifyingIo(io);
        using var motion = new VirtualMotionService(settings.Motion, new());
        motion.Initialize();
        await HomeAsync(motion, 20_000);
        using var bus = new VirtualAdcBus();
        var head = CreateAdcHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        var station = CreateFastening(head, head, observedIo, motion, settings);
        var bolt = Bolt(1, FasteningHead.Pickup, 20, 30);
        var point = new TeachingPosition(TeachingTarget.BoltPosition, MotionGroup.BoltFastening, TeachMode.XYOnly, true) { Bolt = bolt };
        var position = settings.GetBoltPosition(bolt);
        var writes = 0;
        observedIo.OutputChanged += (output, on) =>
        {
            writes++;
            Assert.Equal(OutputIo.PickupTableDown, output);
            Assert.True(on);
            Assert.False(motion.IsMoving);
            Assert.Equal((position.X, position.Y, settings.SafeZ), motion.Position);
        };
        await station.MoveToTeachingPositionAsync(point, position);
        Assert.Equal(downOutput ? 0 : 1, writes);
        Assert.Equal((position.X, position.Y, position.Z), motion.Position);
    }

    // PhysicalIoService notifies every successful write, including an unchanged output.
    private sealed class WriteNotifyingIo : IIoService
    {
        private readonly VirtualIoService _inner;

        public Action<InputIo>? BeforeInputRead { get; set; }

        public WriteNotifyingIo(VirtualIoService inner)
        {
            _inner = inner;
        }

        public event Action<InputIo, bool>? InputChanged
        {
            add => _inner.InputChanged += value;
            remove => _inner.InputChanged -= value;
        }

        public event Action<Exception>? Faulted
        {
            add => _inner.Faulted += value;
            remove => _inner.Faulted -= value;
        }

        public event Action<OutputIo, bool>? OutputChanged;
        public bool IsReady => _inner.IsReady;
        public int TimeoutMilliseconds => _inner.TimeoutMilliseconds;

        public void Initialize()
        {
            _inner.Initialize();
        }

        public void CheckReady()
        {
            _inner.CheckReady();
        }

        public void RefreshInputs()
        {
            _inner.RefreshInputs();
        }

        public bool GetInput(InputIo input)
        {
            BeforeInputRead?.Invoke(input);
            return _inner.GetInput(input);
        }

        public bool GetOutput(OutputIo output)
        {
            return _inner.GetOutput(output);
        }

        public OutputFeedback? GetOutputFeedback(OutputIo output)
        {
            return _inner.GetOutputFeedback(output);
        }

        public void SetOutput(OutputIo output, bool value)
        {
            _inner.SetOutput(output, value);
            OutputChanged?.Invoke(output, value);
        }
    }

    private static void SimulatePickupContact(AdcControllerStub bus, IIoService io)
    {
        bus.SuppressCompletion = !io.GetInput(InputIo.PickupHeadDown);
        io.InputChanged += (input, on) =>
        {
            if (input == InputIo.PickupHeadDown)
                bus.SuppressCompletion = !on;
        };
    }

    private static BoltPoint Bolt(int number, FasteningHead head, double x, double y)
    {
        return new()
        {
            Id = VirtualTestSupport.BoltId(number),
            Head = head,
            X = x,
            Y = y,
            FasteningX = x,
            FasteningY = y,
        };
    }

public enum ShootingPreparationFailure
    {
        None,
        Motion,
        MotionAndCleanup,
        Supply,
        Stop,
        StopAndCleanup,
        SupplyBeforeTravel,
        ClearanceLost,
        CarrierLost,
    }

    [Fact]
    public async Task FasteningResumeReviewUsesCurrentNamesAndMatchesResultsByGuid()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        try
        {
            var recipes = services.GetRequiredService<RecipeManager>();
            var first = new BoltPoint { Name = "Same name" };
            var second = new BoltPoint { Name = "Same name", Head = FasteningHead.Pickup };
            var io = services.GetRequiredService<VirtualIoService>();
            VirtualTestSupport.SetCarrier(io, InputIo.BoltFasteningHeatSink1Present, true);
            var station = services.GetRequiredService<BoltFasteningStation>().Station;
            var result = station.GetAssembly(HeatSinkSlot.HeatSink1).RecordBolt(second.Head, second.Id, new(true, 8));
            recipes.Current.Pcb.BoltPoints = [first, new BoltPoint(second.Id) { Name = "Renamed", Head = second.Head }];
            var review = services.GetRequiredService<OperationViewModel>();
            await review.CheckStartCommand.ExecuteAsync(null);
            Assert.Null(review.FasteningResumeBolts[0].Result);
            Assert.Same(result, review.FasteningResumeBolts[1].Result);
            Assert.Equal("Renamed", review.FasteningResumeBolts[1].Label);
            Assert.Equal("OK", review.FasteningResumeBolts[1].Status);
            Assert.False(review.IsFasteningResumeConfirmed);
            var selected = review.FasteningResumeBolts[1];
            review.SelectedFasteningResumeBolt = selected;
            review.SelectStartAreaCommand.Execute(StartArea.Station2);
            await review.CheckStartCommand.ExecuteAsync(null);
            Assert.Same(selected, review.SelectedFasteningResumeBolt);
            Assert.Same(selected, review.FasteningResumeBolts[1]);
            services.GetRequiredService<BoltFasteningSettings>().FirstFasteningHead = FasteningHead.Pickup;
            await review.CheckStartCommand.ExecuteAsync(null);
            Assert.Same(result, review.FasteningResumeBolts[0].Result);
            Assert.Same(review.FasteningResumeBolts[0], review.SelectedFasteningResumeBolt);
            Assert.Equal("Renamed", review.FasteningResumeBolts[0].Label);
            Assert.Null(review.FasteningResumeBolts[1].Result);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }
}
