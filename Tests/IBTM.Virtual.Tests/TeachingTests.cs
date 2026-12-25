using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IBTM.BackupPlate;
using IBTM.BoltFastening;
using IBTM.Core;
using IBTM.Device;
using IBTM.Inspection;
using IBTM.Mlcp;
using IBTM.PcbPlacement;
using IBTM.PcbSupply;
using IBTM.Storage;
using IBTM.UI;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IBTM.Virtual.Tests.MachineTestSupport;
using static IBTM.Virtual.Tests.VirtualTestSupport;

namespace IBTM.Virtual.Tests;

[Collection("Machine integration")]
public sealed class TeachingTests
{
    [Fact]
    public async Task LvdtUsesSeparateFirstAndRepeatDelaysAndRetractsOnCancellation()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        settings.Mlcp.FirstMeasurementDelayMilliseconds = 80;
        settings.Mlcp.RepeatDelayMilliseconds = 60_000;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var inspection = services.GetRequiredService<InspectionStation>();
        var recipe = services.GetRequiredService<RecipeManager>().Current.BoltInspection;
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            recipe.HeightMeasurementCount = 1;
            var single = await inspection.MeasureHeightAtAsync(new(), stop.Token);
            Assert.True(Assert.Single(single.Readings).ElapsedSeconds >= 0.06);
            Assert.True(inspection.IsProbeRetracted);

            recipe.HeightMeasurementCount = 2;
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = 0;
            services.GetRequiredService<MlcpController>().FrameTransferred += (direction, bytes) =>
            {
                if (direction == MlcpFrameDirection.Transmit)
                    requests++;
            };
            var measurement = inspection.MeasureHeightAtAsync(new(), stop.Token, sample => first.TrySetResult());
            await first.Task.WaitAsync(stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => measurement.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(1, requests);
            Assert.True(inspection.IsProbeRetracted);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LvdtRetractsAfterCancellationBeforeStartOrSensorChangeDuringMeasurement(bool cancel)
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        settings.Mlcp.FirstMeasurementDelayMilliseconds = cancel ? 60_000 : 0;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var inspection = services.GetRequiredService<InspectionStation>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        services.GetRequiredService<RecipeManager>().Current.BoltInspection.HeightMeasurementCount = 2;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var requests = 0;
            services.GetRequiredService<MlcpController>().FrameTransferred += (direction, bytes) =>
            {
                if (direction != MlcpFrameDirection.Transmit)
                    return;
                requests++;
                if (requests == 1)
                    io.SetInput(InputIo.InspectionProbeDown, false);
                else
                    io.SetInput(InputIo.InspectionProbeUp, true);
            };
            var measurement = inspection.MeasureHeightAtAsync(new(), stop.Token);
            if (cancel)
            {
                await WaitUntilAsync(() => io.GetInput(InputIo.InspectionProbeDown));
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => measurement);
                Assert.Equal(0, requests);
            }
            else
            {
                var sample = await measurement;
                Assert.Equal(2, requests);
                Assert.Equal(2, sample.Readings.Length);
            }
            Assert.True(inspection.IsProbeRetracted);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task InspectionTeachingMeasuresReferenceAndBoltWithoutChangingProductionResults()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        settings.InspectionGantry.ProbeOffsetX = 2.5;
        settings.InspectionGantry.ProbeOffsetY = -1.5;
        var connection = new MlcpTests.TestConnection();
        using var controller = new MlcpController(connection);
        await using var services = new ServiceCollection().AddSingleton(OpenMachineStore())
            .AddVirtualApplication(settings).AddSingleton(controller).BuildServiceProvider();
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var io = services.GetRequiredService<VirtualIoService>();
        var motion = services.GetRequiredKeyedService<VirtualMotionService>(MotionGroup.InspectionGantry);
        var recipe = teaching.Recipes.Current;
        recipe.BoltInspection.HeightMeasurementCount = 2;
        var bolt = new BoltPoint { X = 3, Y = 4, MinimumHeight = 1.4, MaximumHeight = 1.6 };
        recipe.Pcb.BoltPoints = [bolt];
        TeachVirtualFiducials(recipe.BoltInspection.Fiducials1);
        recipe.BoltInspection.HeightReference1 = new()
        {
            Point1 = new() { X = 0, Y = 0 }, Point2 = new() { X = 10, Y = 0 }, Point3 = new() { X = 0, Y = 10 },
        };
        var values = new Queue<string>(["9", "10", "9", "11", "10", "12", "11", "13", "12.4", "12.8"]);
        var measuredAt = new List<(double X, double Y)>();
        controller.FrameTransferred += (direction, bytes) =>
        {
            if (direction != MlcpFrameDirection.Transmit)
                return;
            Assert.True(io.GetInput(InputIo.InspectionProbeDown));
            Assert.False(teaching.IsJogXAllowed);
            Assert.False(teaching.IsJogYAllowed);
            Assert.False(teaching.CheckAlignmentCommand.CanExecute(null));
            Assert.False(motion.IsMoving);
            measuredAt.Add((motion.Position.X, motion.Position.Y));
            connection.Reply(Encoding.ASCII.GetBytes("\x05OK,01,+" + values.Dequeue() + "\x03@@\r\n"));
        };
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        teaching.Activate();
        try
        {
            var probe = TeachingRows(teaching)[OutputIo.InspectionProbeDown];
            Assert.True(probe.IsSupported);
            motion.SetServo(MotionAxis.X, false);
            await WaitUntilAsync(() => !probe.ToggleOutputCommand.CanExecute(null));
            motion.SetServo(MotionAxis.X, true);
            await WaitUntilAsync(() => probe.ToggleOutputCommand.CanExecute(null));
            await probe.ToggleOutputCommand.ExecuteAsync(null);
            Assert.True(io.GetInput(InputIo.InspectionProbeDown));
            await Assert.ThrowsAsync<MotionInterlockException>(() => teaching.Inspection.MoveToAsync(new() { X = 9 }));
            motion.SetServo(MotionAxis.X, false);
            await WaitUntilAsync(() => probe.Io.IsOn == true && probe.ToggleOutputCommand.CanExecute(null));
            await probe.ToggleOutputCommand.ExecuteAsync(null);
            Assert.True(io.GetInput(InputIo.InspectionProbeUp));
            motion.SetServo(MotionAxis.X, true);
            await WaitUntilAsync(() => teaching.IsJogXAllowed);

            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.HeightReference2);
            await WaitUntilAsync(() => teaching.MeasureHeightCommand.CanExecute(null));
            io.SetInputs((InputIo.InspectionBackupPlateUp, true), (InputIo.InspectionBackupPlateDown, false));
            Assert.False(teaching.MeasureHeightCommand.CanExecute(null));
            io.SetInputs((InputIo.InspectionBackupPlateUp, false), (InputIo.InspectionBackupPlateDown, true));
            Assert.True(teaching.MeasureHeightCommand.CanExecute(null));
            await teaching.MeasureHeightCommand.ExecuteAsync(null);
            Assert.Null(teaching.InspectionTestMessage);
            Assert.Contains("9.5", teaching.HeightTestResult);
            Assert.Equal(2, teaching.HeightTestSample!.Readings.Length);
            Assert.Null(teaching.HeightTestReference);
            Assert.True(io.GetInput(InputIo.InspectionProbeUp));

            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.BoltReference);
            Assert.Null(teaching.HeightTestResult);
            await teaching.MeasureHeightCommand.ExecuteAsync(null);
            Assert.Null(teaching.InspectionTestMessage);
            Assert.Contains("1.5", teaching.HeightTestResult);
            Assert.Contains("OK", teaching.HeightTestResult);
            Assert.True(teaching.HeightTestSuccess);
            var positions = new[] { (12.5, -1.5), (2.5, -1.5), (12.5, -1.5), (2.5, 8.5), (5.5, 2.5) };
            Assert.Equal(positions.SelectMany(position => new[] { position, position }), measuredAt);
            Assert.Equal(11.1, teaching.HeightTestReference!.Value, 6);
            Assert.Equal(new[] { 12.4, 12.8 }, teaching.HeightTestSample!.Readings.Select(reading => reading.Displacement));
            Assert.True(io.GetInput(InputIo.InspectionProbeUp));
            var assembly = teaching.Inspection.Station.GetAssembly(HeatSinkSlot.HeatSink1);
            Assert.Empty(assembly.HeightResults);
            Assert.Null(assembly.HeightReference);
            Assert.False(teaching.Inspection.Station.Completed);
            Assert.Equal((3d, 4d), (bolt.X, bolt.Y));
        }
        finally
        {
            await teaching.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task InspectionXyRequiresPickupDownOutputOffBeforeAndDuringTravel()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var inspection = services.GetRequiredService<InspectionStation>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        try
        {
            // Hold the UP sensor on while the valve changes.
            io.AutoResponseEnabled = false;
            io.SetOutput(OutputIo.NgCarrierPickupDown, true);
            Assert.Equal(StationCylinderState.Up, inspection.Lift);
            Assert.False(inspection.IsHorizontalMoveAllowed);
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.MoveToAsync(new() { X = 100 }));
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.HomeHorizontalAsync());
            Assert.Equal(OutputBlockReason.None, machine.ToggleDiagnosticOutput(OutputIo.NgCarrierPickupDown));
            Assert.True(inspection.IsHorizontalMoveAllowed);

            var move = inspection.MoveToAsync(new() { X = 100 }, velocity: 1);
            await WaitUntilAsync(() => inspection.Motion.Feedback.IsMoving);
            Assert.Equal(OutputBlockReason.InspectionXyNotStopped, machine.ToggleDiagnosticOutput(OutputIo.NgCarrierPickupDown));
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.SetLiftUpAsync(false));
            Assert.False(io.GetOutput(OutputIo.NgCarrierPickupDown));

            io.SetOutput(OutputIo.NgCarrierPickupDown, true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(StationCylinderState.Up, inspection.Lift);
            Assert.Equal(MachineAlarm.NgCarrierTransfer, services.GetRequiredService<MachineState>().Alarm);
            Assert.False(inspection.Motion.Feedback.IsMoving);
        }
        finally
        {
            io.AutoResponseEnabled = true;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task InspectionXyRequiresRetractedLvdtThroughoutTravel()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var inspection = services.GetRequiredService<InspectionStation>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        try
        {
            var jog = inspection.JogAsync(MotionAxis.Y, 2);
            await WaitUntilAsync(() => inspection.Motion.Feedback.IsMoving);
            Assert.Equal(OutputBlockReason.InspectionXyNotStopped, machine.ToggleDiagnosticOutput(OutputIo.InspectionProbeDown));
            Assert.False(io.GetOutput(OutputIo.InspectionProbeDown));

            io.SetInput(InputIo.InspectionProbeUp, false);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => jog.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(MachineAlarm.Inspection, services.GetRequiredService<MachineState>().Alarm);
            Assert.False(inspection.Motion.Feedback.IsMoving);
            var stopped = inspection.Motion.Feedback.Position;
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.MoveAxisAsync(MotionAxis.Y, 10, 1));
            io.SetInput(InputIo.InspectionProbeDown, true);
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.HomeAxisAsync(MotionAxis.X));
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.HomeHorizontalAsync());
            io.SetInput(InputIo.InspectionProbeUp, true);
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.MoveToAsync(new() { X = 10 }));
            Assert.Equal(stopped, inspection.Motion.Feedback.Position);

            io.SetInput(InputIo.InspectionProbeDown, false);
            await machine.ResetAsync();
            var move = inspection.MoveToAsync(new() { X = 100 }, velocity: 1);
            await WaitUntilAsync(() => inspection.Motion.Feedback.IsMoving);
            io.SetOutput(OutputIo.InspectionProbeDown, true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(MachineAlarm.Inspection, services.GetRequiredService<MachineState>().Alarm);
            Assert.False(inspection.IsHorizontalMoveAllowed);
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.JogAsync(MotionAxis.X, 1));
            await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.InspectionProbeDown, false);
            await machine.ResetAsync();
            await inspection.MoveToAsync(new() { X = 1 });
            Assert.Equal(1, inspection.Motion.Feedback.Position.X);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task InspectionXyRequiresLoweredBackupThroughoutTravel()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var inspection = services.GetRequiredService<InspectionStation>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        try
        {
            var move = inspection.MoveToAsync(new() { X = 100 }, velocity: 1);
            await WaitUntilAsync(() => inspection.Motion.Feedback.IsMoving);
            Assert.Equal(OutputBlockReason.InspectionXyNotStopped, machine.ToggleDiagnosticOutput(OutputIo.InspectionBackupPlateUp));
            io.SetInput(InputIo.InspectionBackupPlateDown, false);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(MachineAlarm.Inspection, services.GetRequiredService<MachineState>().Alarm);
            Assert.False(inspection.IsHorizontalMoveAllowed);
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.MoveAxisAsync(MotionAxis.Y, 10, 1));
            io.SetInput(InputIo.InspectionBackupPlateUp, true);
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.JogAsync(MotionAxis.X, 1));
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.HomeHorizontalAsync());
            io.SetInput(InputIo.InspectionBackupPlateDown, true);
            await Assert.ThrowsAsync<MotionInterlockException>(() => inspection.MoveToWaitingPositionAsync(CancellationToken.None));
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task RegisteringAnOffCentreMarkSavesAndMovesToItsMachineXY()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        settings.InspectionGantry.CameraResolution = 0.1;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var camera = services.GetRequiredService<VirtualCamera>();
        var motion = services.GetRequiredKeyedService<VirtualMotionService>(MotionGroup.InspectionGantry);
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        teaching.Activate();
        try
        {
            teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
            var point = teaching.FilteredPoints.Single(p => p.Position.Target == TeachingTarget.Fiducial1);
            teaching.SelectedPoint = point;
            var mark = point.Fiducial!;
            mark.WhiteMark = true;
            mark.ReferenceDiameterMm = 2.8;
            await teaching.Inspection.MoveToAsync(new() { X = 6, Y = 16 });
            camera.SourceImage = FiducialTests.CircleImage((112, 92, 14));
            await WaitUntilAsync(() => teaching.IsFiducialCaptureAllowed);
            await teaching.RegisterFiducialCommand.ExecuteAsync(null);
            Assert.Null(teaching.CameraError);
            Assert.Null(teaching.SaveError);
            Assert.Equal(7.2, point.Coordinates!.X, 8);
            Assert.Equal(16.8, point.Coordinates.Y, 8);
            var entries = services.GetRequiredService<ApplicationLog>().Snapshot();
            Assert.Contains(entries, e => e.Message.Contains("Fiducial detected teaching register/")
                && e.Message.Contains("image-center delta=(1.200, 0.800) mm"));
            Assert.Contains(entries, e => e.Message.Contains("Fiducial saved teaching register/")
                && e.Message.Contains("taught XY=(7.200, 16.800) mm"));

            var store = services.GetRequiredService<MachineStore>();
            var saved = store.LoadRecipe(teaching.Recipes.Current.Name).BoltInspection.Fiducials1.First;
            Assert.Equal(point.Coordinates.X, saved.MarkPosition!.X);
            Assert.Equal(point.Coordinates.Y, saved.MarkPosition.Y);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(saved));
            Assert.False(json.RootElement.TryGetProperty("CameraPosition", out _));
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.Equal(7.2, motion.Position.X, 6);
            Assert.Equal(16.8, motion.Position.Y, 6);

            // A centred mark after the move must give zero correction on the next inspection.
            camera.SourceImage = FiducialTests.CircleImage((100, 100, 14));
            var observation = await teaching.Inspection.FindFiducialAsync(saved, CancellationToken.None);
            Assert.Equal(7.2, observation.Reference.X, 8);
            Assert.Equal(16.8, observation.Reference.Y, 8);
            Assert.Equal(observation.Reference.X, observation.Measured.X, 6);
            Assert.Equal(observation.Reference.Y, observation.Measured.Y, 6);

            var planePoint = teaching.FilteredPoints.Single(p => p.Position.Target == TeachingTarget.HeightReference1);
            teaching.SelectedPoint = planePoint;
            Assert.Null(teaching.CameraImage);
            Assert.False(teaching.IsAddBoltPointAllowed);
            Assert.False(teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(planePoint.Coordinates);
            teaching.SelectedPoint = teaching.FilteredPoints.Single(p => p.Position.Target == TeachingTarget.DataMatrix);
            Assert.False(teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.SelectedPoint.Coordinates);
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
            Assert.Empty(teaching.Recipes.Current.Pcb.BoltPoints);

            teaching.SelectedPoint = teaching.FilteredPoints.Single(p => p.Position.Target == TeachingTarget.Fiducial2);
            var second = teaching.SelectedPoint.Fiducial!;
            second.WhiteMark = true;
            second.ReferenceDiameterMm = 2.8;
            await teaching.Inspection.MoveToAsync(new() { X = 20, Y = 16 });
            await WaitUntilAsync(() => teaching.IsFiducialCaptureAllowed);
            await teaching.RegisterFiducialCommand.ExecuteAsync(null);
            Assert.True(second.IsRegistered);
            teaching.SelectedPoint = planePoint;
            await teaching.Inspection.MoveToAsync(new() { X = 2, Y = 3 });
            camera.SourceImage = new(2, 2, 6, Enumerable.Repeat((byte)41, 12).ToArray());
            motion.PositionChanged += (x, y, z) => camera.SourceImage = FiducialTests.CircleImage((100, 100, 14));
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            Assert.Equal(2, teaching.CameraImage!.PixelWidth);
            var recipeName = teaching.Recipes.Current.Name;
            await teaching.Recipes.LoadAsync(recipeName);
            teaching.SelectedPoint = teaching.FilteredPoints.Single(p => p.Position.Target == TeachingTarget.Fiducial1);
            await WaitUntilAsync(() => teaching.CameraImage is { PixelWidth: 200 });
            teaching.SelectedPoint = teaching.FilteredPoints.Single(p => p.Position.Target == TeachingTarget.HeightReference1);
            Assert.Equal(2, teaching.CameraImage!.PixelWidth);
            Assert.Equal((2d, 3d), (teaching.SelectedPoint.Coordinates!.X, teaching.SelectedPoint.Coordinates.Y));
            var savedPhoto = teaching.CameraImage;
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            Assert.True(teaching.Inspection.IsLiveView);
            Assert.NotSame(savedPhoto, teaching.CameraImage);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            Assert.False(teaching.Inspection.IsLiveView);
            Assert.Same(savedPhoto, teaching.CameraImage);
            teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
            Assert.Null(teaching.CameraImage);
        }
        finally
        {
            await teaching.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task InspectionTeachingMeasuresFreshMarksForEachMoveRecordAndHeightTest()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        settings.InspectionGantry.CameraResolution = 0.1;
        settings.InspectionGantry.ProbeOffsetX = 2;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var camera = services.GetRequiredService<VirtualCamera>();
        var motion = services.GetRequiredKeyedService<VirtualMotionService>(MotionGroup.InspectionGantry);
        var fiducials = teaching.Recipes.Current.BoltInspection.Fiducials1;
        var bolt = new BoltPoint
        {
            Head = FasteningHead.Pickup, X = 3, Y = 4, FasteningX = 30, FasteningY = 40,
        };
        teaching.Recipes.Current.Pcb.BoltPoints.Add(bolt);
        var referenceImage = FiducialTests.CircleImage((100, 100, 14));
        foreach (var mark in new[] { fiducials.First, fiducials.Second })
        {
            mark.MarkPosition = new() { X = ReferenceEquals(mark, fiducials.First) ? 0 : 10 };
            mark.WhiteMark = true;
            mark.ReferenceDiameterMm = 2.8;
            mark.Contour = FiducialDetector.Detect(referenceImage, mark, settings.InspectionGantry.CameraResolution, registering: true).Contour;
            mark.ImageWidth = mark.ImageHeight = 200;
        }
        teaching.Recipes.Current.BoltInspection.HeightReference1.Point1 = new() { X = 3, Y = 4 };
        camera.SourceImage = FiducialTests.CircleImage((110, 95, 14));
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        teaching.Activate();
        try
        {
            var boltPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt == bolt);
            var planePoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.HeightReference1);
            teaching.SelectedPoint = planePoint;
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            Assert.True(camera.IsLiveView);
            void ShowPlaneAtCorrectedPosition(double x, double y, double z)
            {
                if (Math.Abs(x - 4) < 0.0001 && Math.Abs(y - 4.5) < 0.0001)
                    camera.SourceImage = new(2, 2, 6, new byte[12]);
            }
            motion.PositionChanged += ShowPlaneAtCorrectedPosition;
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            motion.PositionChanged -= ShowPlaneAtCorrectedPosition;
            Assert.Null(teaching.SaveError);
            Assert.Null(teaching.InspectionTestMessage);
            Assert.Contains("+1", teaching.AlignmentTestResult);
            Assert.Contains("+0.5", teaching.AlignmentTestResult);
            var log = services.GetRequiredService<ApplicationLog>();
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("Fiducial alignment teaching alignment/")
                && e.Message.Contains("midpoint delta=(1.000, 0.500) mm"));
            Assert.Equal(4, motion.Position.X, 6);
            Assert.Equal(4.5, motion.Position.Y, 6);
            Assert.True(camera.IsLiveView);
            await WaitUntilAsync(() => teaching.CameraImage?.PixelWidth == 2);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            Assert.Null(teaching.Inspection.Station.GetAssembly(HeatSinkSlot.HeatSink1).Alignment);
            Assert.Equal(0, fiducials.First.MarkPosition!.X);

            // No change to the carrier input or work. The next command must see the new mark positions.
            camera.SourceImage = FiducialTests.CircleImage((120, 90, 14));
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            Assert.Equal((2d, 3.5d), (planePoint.Coordinates!.X, planePoint.Coordinates.Y));
            Assert.Equal((4d, 4.5d), (motion.Position.X, motion.Position.Y));

            var barcodePoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.DataMatrix);
            teaching.SelectedPoint = barcodePoint;
            Assert.False(teaching.RecordInspectionPositionCommand.CanExecute(null));
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.CameraError);
            Assert.Equal((2d, 3.5d), (barcodePoint.Coordinates!.X, barcodePoint.Coordinates.Y));
            camera.SourceImage = FiducialTests.CircleImage((110, 95, 14));
            await teaching.Inspection.MoveToAsync(new() { X = 1, Y = 2 });
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            Assert.Equal((3d, 4d), (motion.Position.X, motion.Position.Y));

            var barcodeImage = RecordedImage(teaching)!;
            var region = barcodeImage.Metadata.Region;
            var store = services.GetRequiredService<MachineStore>();
            var photo = store.LoadRecipeImage(teaching.Recipes.Current.Name, barcodeImage.Metadata.Number);
            camera.SourceImage = FiducialTests.CircleImage((120, 90, 14));
            await WaitUntilAsync(() => teaching.RecordInspectionPositionCommand.CanExecute(null));
            await teaching.RecordInspectionPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            Assert.Equal((1d, 3d), (barcodePoint.Coordinates.X, barcodePoint.Coordinates.Y));
            Assert.Equal((3d, 4d), (motion.Position.X, motion.Position.Y));
            Assert.Same(barcodeImage, RecordedImage(teaching));
            camera.SourceImage = FiducialTests.CircleImage((110, 95, 14));
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.Equal((2d, 3.5d), (motion.Position.X, motion.Position.Y));

            teaching.SelectedPoint = boltPoint;
            await teaching.Inspection.MoveToAsync(new() { X = 18, Y = 27.5 });
            await WaitUntilAsync(() => teaching.IsRecordInspectionPositionAllowed);
            await teaching.RecordInspectionPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            fiducials.First.MaximumShapeError = 0.1;
            fiducials.Second.MaximumShapeError = 0.5;
            await teaching.SaveCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            var savedRecipe = store.LoadRecipe(teaching.Recipes.Current.Name);
            var barcode = savedRecipe.FindInspectionImage(HeatSinkSlot.HeatSink1, null)!;
            Assert.Equal((1d, 3d), (barcode.Center!.X, barcode.Center.Y));
            Assert.Equal(region, barcode.Region);
            Assert.Equal(photo, store.LoadRecipeImage(savedRecipe.Name, barcode.Number));
            Assert.Equal(0.1, savedRecipe.BoltInspection.Fiducials1.First.MaximumShapeError);
            Assert.Equal(0.5, savedRecipe.BoltInspection.Fiducials1.Second.MaximumShapeError);
            var stored = savedRecipe.Pcb.BoltPoints.Single(point => point.Id == bolt.Id);
            Assert.Equal(17d, stored.X!.Value, 6);
            Assert.Equal(27d, stored.Y!.Value, 6);
            Assert.Equal((30d, 40d), (stored.FasteningX, stored.FasteningY));
            await teaching.Inspection.MoveToAsync(new() { X = 5, Y = 2 });
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            Assert.Equal(18, motion.Position.X, 6);
            Assert.Equal(27.5, motion.Position.Y, 6);

            await WaitUntilAsync(() => teaching.IsAddBoltPointAllowed);
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
            Assert.Null(teaching.CameraError);
            var added = teaching.SelectedPoint!.Position.Bolt!;
            Assert.NotEqual(bolt.Id, added.Id);
            Assert.Equal((stored.X, stored.Y), (added.X, added.Y));

            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.HeightReference1);
            // Each trial reads the current product again instead of reusing the previous correction.
            camera.SourceImage = FiducialTests.CircleImage((120, 90, 14));
            await teaching.MeasureHeightCommand.ExecuteAsync(null);
            Assert.Null(teaching.InspectionTestMessage);
            Assert.NotNull(teaching.HeightTestResult);
            Assert.Equal(6, motion.Position.X, 2);
            Assert.Equal(4.5, motion.Position.Y, 2);

            camera.SourceImage = FiducialTests.CircleImage();
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.Contains(UiText.Get("Fiducial 1"), teaching.SaveError);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("Fiducial rejected teaching alignment/")
                && e.Message.Contains("/1:") && e.Level == "WARNING");
            Assert.Equal((0d, 0d), (motion.Position.X, motion.Position.Y));
            Assert.True(camera.IsLiveView);
            await WaitUntilAsync(() => teaching.CameraImage?.PixelWidth == 200);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            await teaching.CheckAlignmentCommand.ExecuteAsync(null);
            Assert.Null(teaching.AlignmentTestResult);
            Assert.NotNull(teaching.InspectionTestError);
            Assert.Null(teaching.Inspection.Station.GetAssembly(HeatSinkSlot.HeatSink1).FiducialError);
            camera.SourceImage = referenceImage;
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.NotNull(teaching.AlignmentTestResult);
            Assert.Null(teaching.InspectionTestError);
            Assert.Null(teaching.SaveError);
            camera.SourceImage = FiducialTests.CircleImage();
            teaching.SelectedPoint = boltPoint;
            await WaitUntilAsync(() => teaching.IsRecordInspectionPositionAllowed);
            await teaching.RecordInspectionPositionCommand.ExecuteAsync(null);
            Assert.NotNull(teaching.SaveError);
            Assert.Equal((stored.X, stored.Y), (bolt.X, bolt.Y));
            teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
            Assert.Null(teaching.AlignmentTestResult);
            Assert.Null(teaching.HeightTestResult);
        }
        finally
        {
            await teaching.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingTheSelectedHeatSinkAfterTeachingAlignmentStopsTheMoveOrMeasurement(bool measureHeight)
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var io = services.GetRequiredService<VirtualIoService>();
        TeachInspectionReferences(teaching.Recipes.Current);
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        teaching.Activate();
        try
        {
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.HeightReference2);
            io.SetInput(InputIo.InspectionHeatSink1Present, true);
            var probeLowered = false;
            io.OutputChanged += (output, value) => probeLowered |= output == OutputIo.InspectionProbeDown && value;
            teaching.PropertyChanged += (sender, args) =>
            {
                if (args.PropertyName == nameof(teaching.AlignmentTestResult) && teaching.AlignmentTestResult is not null)
                    io.SetInput(InputIo.InspectionHeatSink1Present, false);
            };
            if (measureHeight)
                await teaching.MeasureHeightCommand.ExecuteAsync(null);
            else
                await teaching.MoveToPointCommand.ExecuteAsync(null);

            Assert.False(io.GetInput(InputIo.InspectionHeatSink1Present));
            Assert.Equal(UiText.Get("Inspection target changed"), teaching.InspectionTestMessage);
            Assert.True(IsAt(teaching.Inspection.Motion.Feedback, teaching.Recipes.Current.BoltInspection.Fiducials1.Second.MarkPosition!));
            Assert.False(probeLowered);
            Assert.Null(teaching.AlignmentTestResult);
            Assert.Null(teaching.HeightTestResult);
        }
        finally
        {
            await teaching.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CancelledTeachingMeasurementWaitsForProbeRetractionAtTheSamePoint(bool retracted, bool removeHeatSink)
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        settings.Options.TimeoutMilliseconds = 1000;
        using var controller = new MlcpController(new MlcpTests.TestConnection());
        await using var services = new ServiceCollection().AddSingleton(OpenMachineStore())
            .AddVirtualApplication(settings).AddSingleton(controller).BuildServiceProvider();
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var io = services.GetRequiredService<VirtualIoService>();
        var motion = services.GetRequiredKeyedService<VirtualMotionService>(MotionGroup.InspectionGantry);
        var bolt = new BoltPoint { X = 3, Y = 4, MinimumHeight = 0, MaximumHeight = 2 };
        teaching.Recipes.Current.Pcb.BoltPoints = [bolt];
        TeachInspectionReferences(teaching.Recipes.Current);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.FrameTransferred += (direction, bytes) =>
        {
            if (direction == MlcpFrameDirection.Transmit)
                requested.TrySetResult();
        };
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        teaching.Activate();
        try
        {
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.BoltReference);
            io.SetInput(InputIo.InspectionHeatSink1Present, true);
            await WaitUntilAsync(() => teaching.MeasureHeightCommand.CanExecute(null));
            var pending = teaching.MeasureHeightCommand.ExecuteAsync(null);
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var position = motion.Position;
            Assert.True(teaching.StopInspectionTestCommand.CanExecute(null));
            Assert.False(teaching.IsToggleLiveViewAllowed);
            io.AutoResponseEnabled = false;
            if (removeHeatSink)
                io.SetInput(InputIo.InspectionHeatSink1Present, false);
            else
                teaching.StopInspectionTestCommand.Execute(null);
            await WaitUntilAsync(() => !io.GetOutput(OutputIo.InspectionProbeDown));
            Assert.False(pending.IsCompleted);
            Assert.False(teaching.Inspection.IsHorizontalMoveAllowed);
            if (retracted)
                io.SetInputs((InputIo.InspectionProbeUp, true), (InputIo.InspectionProbeDown, false));
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Null(teaching.HeightTestResult);
            Assert.False(teaching.StopInspectionTestCommand.CanExecute(null));
            if (retracted)
                Assert.Equal(UiText.Get(removeHeatSink ? "Inspection target changed" : "Cancelled"), teaching.InspectionTestMessage);
            else
            {
                Assert.NotNull(teaching.InspectionTestError);
                Assert.Equal(MachineAlarm.Inspection, teaching.State.Alarm);
                await Assert.ThrowsAsync<MotionInterlockException>(() => teaching.Inspection.MoveToAsync(new() { X = 10 }));
            }
            Assert.Equal(position, motion.Position);
            Assert.Equal(retracted, teaching.Inspection.IsProbeRetracted);
            Assert.Empty(teaching.Inspection.Station.GetAssembly(HeatSinkSlot.HeatSink1).HeightResults);
        }
        finally
        {
            await teaching.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task BackupTeachingUsesItsOwnAxisAndPersistsBothHeights()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.BoltFastening);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var backup = services.GetRequiredKeyedService<IAxisMotion>(MotionGroup.BoltFasteningBackup);
        var gantry = services.GetRequiredKeyedService<IXyMotion>(MotionGroup.BoltFastening);
        settings.BoltFasteningBackup.TransferHeight = null;
        settings.BoltFasteningBackup.FasteningHeight = null;
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        try
        {
            teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
            teaching.Activate();
            var transfer = teaching.FilteredPoints[^2];
            var fastening = teaching.FilteredPoints[^1];
            Assert.Equal(TeachingTarget.BackupTransferHeight, transfer.Position.Target);
            Assert.Equal(TeachingTarget.BackupFasteningHeight, fastening.Position.Target);
            Assert.Null(transfer.Coordinates);
            Assert.Null(fastening.Coordinates);
            var gantryPosition = gantry.Position;

            teaching.SelectedPoint = transfer;
            Assert.Same(backup, teaching.Motion.Feedback);
            Assert.False(teaching.IsJogXAllowed);
            Assert.False(teaching.IsJogYAllowed);
            Assert.False(teaching.IsMoveToPointAllowed);
            Assert.False(teaching.IsMoveToHorizontalZAllowed);
            SetBackupPosition(services, 1.25);
            await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            Assert.Equal(1.25, transfer.Coordinates!.Z);

            teaching.SelectedPoint = fastening;
            SetBackupPosition(services, 4.75);
            await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            var saved = services.GetRequiredService<MachineStore>().LoadSettings().Get<BackupPlateSettings>();
            Assert.Equal(1.25, saved.TransferHeight);
            Assert.Equal(4.75, saved.FasteningHeight);

            teaching.StepDistance = 0.25;
            await WaitUntilAsync(() => teaching.IsStepZPlusAllowed);
            await teaching.StepCommand.ExecuteAsync(TeachingDirection.ZPlus);
            Assert.Equal(5, backup.Position.Z, 3);
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.Equal(4.75, backup.Position.Z, 3);
            Assert.Equal(gantryPosition, gantry.Position);

            // Rebuilding the list while a backup point is selected must not reassign the gantry points.
            teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
            Assert.Equal(MotionGroup.BoltFasteningBackup, teaching.ActiveMotionGroup);
            Assert.All(teaching.FilteredPoints.SkipLast(2),
                point => Assert.Equal(MotionGroup.BoltFastening, point.Position.MotionGroup));
            teaching.JogSpeed = 1;
            await WaitUntilAsync(() => teaching.IsJogZAllowed);
            var jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.ZPlus);
            try
            {
                await WaitUntilAsync(() => backup.IsMoving);
                teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.SafeZ);
                await jog.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(backup.IsMoving);
                Assert.Same(gantry, teaching.Motion.Feedback);
                Assert.Equal(gantryPosition, gantry.Position);
            }
            finally
            {
                teaching.JogStopCommand.Execute(null);
                await jog;
            }
            Assert.False(services.GetRequiredService<MachineState>().IsError);
        }
        finally
        {
            teaching.Deactivate();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task BackupTeachingRequiresHomeAndRaisedTooling()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.BoltFastening);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var backup = services.GetRequiredKeyedService<IAxisMotion>(MotionGroup.BoltFasteningBackup);
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        try
        {
            teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
            teaching.SelectedPoint = teaching.FilteredPoints.Single(
                point => point.Position.Target == TeachingTarget.BackupFasteningHeight);
            Assert.False(teaching.IsJogZAllowed);
            Assert.False(teaching.IsTeachCurrentPositionAllowed);
            await teaching.StepCommand.ExecuteAsync(TeachingDirection.ZPlus);
            Assert.Equal(0, backup.Position.Z);

            await teaching.HomeCommand.ExecuteAsync(null);
            Assert.True(backup.GetAxisState(MotionAxis.Z).Homed);
            Assert.False(services.GetRequiredKeyedService<IXyMotion>(MotionGroup.BoltFastening)
                .GetAxisState(MotionAxis.Z).Homed);
            await WaitUntilAsync(() => teaching.IsJogZAllowed);

            await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PickupTableDown, true, default);
            Assert.False(teaching.IsJogZAllowed);
            Assert.False(teaching.IsMoveToPointAllowed);
            Assert.Equal(TeachingMotionHint.RaiseFasteningTooling, teaching.MotionHint);
            await teaching.StepCommand.ExecuteAsync(TeachingDirection.ZPlus);
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.Equal(0, backup.Position.Z);
            await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, default);

            await WaitUntilAsync(() => teaching.IsJogZAllowed);
            var jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.ZPlus);
            try
            {
                await WaitUntilAsync(() => backup.IsMoving);
                io.SetInput(InputIo.ShootingHeadUp, false);
                await jog.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(backup.IsMoving);
            }
            finally
            {
                teaching.JogStopCommand.Execute(null);
                await jog;
            }
            Assert.False(services.GetRequiredService<MachineState>().IsError);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(MotionGroup.PcbSupply, HardwareArea.PcbSupply, MachineUnit.PcbSupply)]
    [InlineData(MotionGroup.PcbPlacementHandler, HardwareArea.PcbPlacementHandler, MachineUnit.PcbPlacement)]
    public async Task TeachingHandlerJogAndStepKeepCurrentZ(
        MotionGroup group, HardwareArea area, MachineUnit unit)
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(unit);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var motion = services.GetRequiredKeyedService<IXyMotion>(group);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        teaching.SelectedTeachingUnit = area;
        await motion.MoveAxisAsync(MotionAxis.Z, 7, 1_000);
        try
        {
            await WaitUntilAsync(() => teaching.Motion.Position.Z == 7
                && teaching.IsStepXPlusAllowed);
            Assert.Equal(TeachingMotionHint.None, teaching.MotionHint);
            var before = motion.Position;
            await teaching.StepCommand.ExecuteAsync(TeachingDirection.XPlus);
            Assert.Equal(before.X + teaching.StepDistance, motion.Position.X, 3);
            Assert.Equal(before.Y, motion.Position.Y);
            Assert.Equal(7, motion.Position.Z);

            await WaitUntilAsync(() => teaching.IsJogYAllowed);
            var jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.YPlus);
            try
            {
                await WaitUntilAsync(() => motion.Position.Y > before.Y);
                Assert.Equal(7, motion.Position.Z);
            }
            finally
            {
                teaching.JogStopCommand.Execute(null);
                await jog.WaitAsync(TimeSpan.FromSeconds(2));
            }
            Assert.False(motion.IsMoving);
            Assert.Equal(MachineAlarm.None, state.Alarm);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task SupplyTeachingMoveButtonsUseSelectedXyzWithoutOperatingPneumatics()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.PcbSupply);
        settings.PcbSupply.TravelZ = 3;
        settings.PcbSupply.HandoffPosition = new() { X = 20, Y = 15, Z = 7 };
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var supply = services.GetRequiredService<PcbSupplier>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        try
        {
            teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
            var points = teaching.FilteredPoints.ToDictionary(point => point.Position.Target);
            points[TeachingTarget.SupplyPcb1Pick].Teach(10, 30, 5);
            points[TeachingTarget.SupplyPcb2Pick].Teach(40, 45, 8);
            var motion = supply.Motion.Feedback;
            motion.PositionChanged += (x, y, z) =>
            {
                if (motion.IsMovingHorizontal)
                    Assert.Equal(settings.PcbSupply.TravelZ, z);
            };
            var pneumaticCommanded = false;
            io.OutputChanged += (output, on) => pneumaticCommanded |= output is
                OutputIo.PcbSupplyRotate or OutputIo.PcbSupplyGripperClosed or OutputIo.PcbSupplyIpmFixerForward;

            teaching.SelectedPoint = points[TeachingTarget.SupplyPcb1Pick];
            Assert.Equal(PcbSupplyRotationState.Unrotated, supply.Rotation);
            Assert.False(teaching.IsMoveToPointAllowed);
            teaching.SelectedPoint = points[TeachingTarget.SupplyHandoff];
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.Equal((20d, 15d, 7d), motion.Position);
            Assert.False(pneumaticCommanded);
            await supply.SetTeachingRotationAsync(true);
            pneumaticCommanded = false;

            foreach (var target in new[]
            {
                TeachingTarget.SupplyPcb1Pick, TeachingTarget.SupplyPcb2Pick,
                TeachingTarget.SafeZ, TeachingTarget.SupplyHandoff,
            })
            {
                teaching.SelectedPoint = points[target];
                var before = motion.Position;
                var destination = teaching.SelectedPoint.Coordinates!;
                await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
                await teaching.MoveToPointCommand.ExecuteAsync(null);
                Assert.Equal(target == TeachingTarget.SafeZ
                    ? (before.X, before.Y, destination.Z)
                    : (destination.X, destination.Y, destination.Z), motion.Position);
                Assert.Equal(PcbSupplyRotationState.Rotated, supply.Rotation);
                Assert.False(pneumaticCommanded);
                Assert.Null(teaching.SaveError);
                Assert.Equal(MachineAlarm.None, state.Alarm);
            }

            settings.PcbSupply.Motion.HorizontalSpeed = 20;
            teaching.SelectedPoint = points[TeachingTarget.SupplyPcb1Pick];
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            var move = teaching.MoveToPointCommand.ExecuteAsync(null);
            try
            {
                await WaitUntilAsync(() => motion.IsMovingHorizontal);
                teaching.SelectedPoint = points[TeachingTarget.SupplyPcb2Pick];
                await move.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(motion.IsMoving);
                Assert.Equal(settings.PcbSupply.TravelZ, motion.Position.Z);
                Assert.False(VirtualTestSupport.IsAt(motion, points[TeachingTarget.SupplyPcb1Pick].Coordinates!));
                Assert.False(VirtualTestSupport.IsAt(motion, points[TeachingTarget.SupplyPcb2Pick].Coordinates!));
                Assert.False(pneumaticCommanded);
                Assert.Null(teaching.SaveError);
                Assert.Equal(MachineAlarm.None, state.Alarm);
            }
            finally
            {
                teaching.MoveToPointCommand.Cancel();
                await move;
            }
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeachingPickupLowersOnlyTableAfterFeederXy(bool? duringDescent)
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.BoltFastening);
        settings.BoltFastening.SafeZ = 3;
        settings.BoltFastening.PickupPosition = new() { X = 20, Y = 15, Z = 8 };
        settings.BoltFastening.Motion.HorizontalSpeed = 100;
        settings.BoltFastening.Motion.ZSpeed = 50;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var station = services.GetRequiredService<BoltFasteningStation>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        try
        {
            teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
            teaching.SelectedPoint = teaching.FilteredPoints.Single(
                point => point.Position.Target == TeachingTarget.BoltPickup);
            var motion = station.Motion.Feedback;
            var lost = false;
            motion.PositionChanged += (x, y, z) =>
            {
                if (duringDescent is { } descent && !lost && (descent
                    ? x == 20 && y == 15 && z > settings.BoltFastening.SafeZ + 0.1
                    : motion.IsMovingHorizontal && x > 0.1))
                {
                    lost = true;
                    io.SetInputs((InputIo.PickupTableDown, false), (InputIo.PickupTableUp, false));
                }
            };
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            await teaching.MoveToPointCommand.ExecuteAsync(null);

            Assert.Equal(duringDescent is not null, lost);
            Assert.False(motion.IsMoving);
            if (duringDescent is null)
            {
                Assert.Equal(MachineAlarm.None, state.Alarm);
                Assert.True(VirtualTestSupport.IsAt(motion, settings.BoltFastening.PickupPosition));
                Assert.Equal(StationCylinderState.Down, station.PickupTablePosition);
                Assert.Equal(StationCylinderState.Up, station.PickupHeadPosition);
                io.SetInput(InputIo.PickupFeederBoltDetected, true);
                io.SetOutput(OutputIo.PickupHeadVacuumPump, true);
                await WaitUntilAsync(() => io.GetInput(InputIo.PickupHeadVacuumDetected));
                Assert.False(io.GetOutput(OutputIo.ShootingHeadVacuumPump));
                Assert.False(io.GetOutput(OutputIo.ShootBolt));
            }
            else
            {
                Assert.Equal(MachineAlarm.BoltFastening, state.Alarm);
                Assert.False(VirtualTestSupport.IsAt(motion, settings.BoltFastening.PickupPosition));
                if (duringDescent == false)
                    Assert.Equal(settings.BoltFastening.SafeZ, motion.Position.Z);
                else
                    Assert.True(motion.Position.Z < settings.BoltFastening.PickupPosition.Z);
            }
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task TeachingPlacementZAdjustsWithHandlerDownWhileXyAndMoveToStayBlocked()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.PcbPlacement);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var placement = services.GetRequiredService<PcbPlacer>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        try
        {
            await placement.SetLiftDownAsync(true);
            await WaitUntilAsync(() => teaching.IsStepZPlusAllowed);
            Assert.Equal(StationCylinderState.Down, placement.Lift);
            foreach (var direction in new[] { TeachingDirection.XPlus, TeachingDirection.YPlus })
            {
                Assert.False(direction == TeachingDirection.XPlus ? teaching.IsJogXAllowed : teaching.IsJogYAllowed);
                Assert.False(teaching.IsStepAllowed(direction));
            }
            Assert.False(teaching.IsMoveToHorizontalZAllowed);
            foreach (var target in new[] { TeachingTarget.PlacementHandoff, TeachingTarget.PlacementReceiveZ })
            {
                teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == target);
                Assert.False(teaching.IsMoveToPointAllowed);
            }

            var before = placement.Motion.Feedback.Position;
            await teaching.StepCommand.ExecuteAsync(TeachingDirection.ZPlus);
            Assert.Equal(before.Z + teaching.StepDistance, placement.Motion.Feedback.Position.Z, 6);
            await WaitUntilAsync(() => teaching.IsStepZMinusAllowed);
            await teaching.StepCommand.ExecuteAsync(TeachingDirection.ZMinus);
            Assert.Equal(before, placement.Motion.Feedback.Position);

            await WaitUntilAsync(() => teaching.IsJogZAllowed);
            var jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.ZPlus);
            try
            {
                await WaitUntilAsync(() => placement.Motion.Feedback.Position.Z > before.Z);
                Assert.Equal(MotionCommand.Adjustment, placement.Motion.Feedback.Command);
                Assert.Equal(StationCylinderState.Down, placement.Lift);
                Assert.Equal(MachineAlarm.None, state.Alarm);
            }
            finally
            {
                teaching.JogStopCommand.Execute(null);
                await jog.WaitAsync(TimeSpan.FromSeconds(2));
            }

            Assert.False(placement.Motion.Feedback.IsMoving);
            Assert.Equal(before.X, placement.Motion.Feedback.Position.X);
            Assert.Equal(before.Y, placement.Motion.Feedback.Position.Y);
            Assert.Equal(StationCylinderState.Down, placement.Lift);
            Assert.Equal(MachineAlarm.None, state.Alarm);
            await Assert.ThrowsAsync<MotionInterlockException>(
                () => placement.MoveAxisAsync(MotionAxis.Z, before.Z));
            await placement.SetLiftDownAsync(false);
            await WaitUntilAsync(() => teaching.IsStepXPlusAllowed);
            Assert.True(teaching.IsMoveToHorizontalZAllowed);
            Assert.True(teaching.IsMoveToPointAllowed);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeachingHomeUsesSharedAxesAndCancelsTheWholeUnit(bool stopButton)
    {
        var settings = FlowSettings();
        settings.InspectionGantry.Motion.HorizontalHome.SearchSpeed = 1;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var gantry = services.GetRequiredService<InspectionStation>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        io.SetInput(InputIo.Door1Open, false);
        Assert.True(machine.IsHomeAllowed);
        await machine.HomeAsync(CancellationToken.None);
        await WaitUntilAsync(() => state.FeedbackReadiness.Homed);
        io.SetInput(InputIo.Door1Open, true);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        await gantry.MoveToAsync(new() { X = 10, Y = 7 }, 10_000);
        await WaitUntilAsync(() => teaching.IsHomeAllowed);

        var home = teaching.HomeCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => gantry.Motion.Feedback.IsMoving);
        io.SetInput(InputIo.Door1Open, false);
        Assert.Equal(HomeBlockReason.None, teaching.HomeBlock);
        Assert.True(gantry.Motion.Feedback.IsMoving);
        if (stopButton)
            teaching.JogStopCommand.Execute(null);
        else
            teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        await home.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(gantry.Motion.Feedback.IsMoving);
        Assert.False(state.IsHoming);
        Assert.False(gantry.Motion.Feedback.GetAxisState(MotionAxis.X).Homed);
        Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        Assert.NotEqual((0, 0, 0), gantry.Motion.Feedback.Position);

        settings.InspectionGantry.Motion.HorizontalHome.SearchSpeed = 10_000;
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        await WaitUntilAsync(() => teaching.IsHomeAllowed);
        await teaching.HomeCommand.ExecuteAsync(null);
        Assert.True(gantry.Motion.Feedback.GetAxisState(MotionAxis.X).Homed);
        Assert.True(gantry.Motion.Feedback.GetAxisState(MotionAxis.Y).Homed);
        Assert.Equal((0, 0, 0), gantry.Motion.Feedback.Position);

        await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.NgCarrierPickupDown, true);
        var homeStarted = false;
        gantry.Motion.Feedback.MovingChanged += moving => homeStarted |= moving;
        await teaching.HomeCommand.ExecuteAsync(null);
        Assert.True(homeStarted);
        Assert.True(io.GetInput(InputIo.NgCarrierPickupUp));
        Assert.Equal((0, 0, 0), gantry.Motion.Feedback.Position);
        await WaitUntilAsync(() => teaching.IsHomeAllowed);
    }

    [Theory]
    [InlineData(HardwareArea.PcbSupply, MotionGroup.PcbSupply)]
    [InlineData(HardwareArea.PcbPlacementHandler, MotionGroup.PcbPlacementHandler)]
    [InlineData(HardwareArea.BoltFastening, MotionGroup.BoltFastening)]
    public async Task TeachingHomeCompletesZBeforeXYWithoutMovingToTravelHeight(
        HardwareArea unit,
        MotionGroup group)
    {
        var settings = FlowSettings();
        settings.PcbSupply.TravelZ = 8;
        settings.PcbPlacementHandler.HandoffPosition.Z = 8;
        settings.BoltFastening.SafeZ = 8;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        await machine.InitializeAsync();
        var motion = services.GetRequiredKeyedService<IXyMotion>(group);
        await machine.HomeAsync(group, CancellationToken.None, MotionAxis.Z);
        await motion.MoveToXYAsync(10, 7, 10_000);
        await motion.MoveAxisAsync(MotionAxis.Z, 20, 10_000);
        var positions = new ConcurrentQueue<(double X, double Y, double Z, bool ZHomed)>();
        motion.PositionChanged += (x, y, z) =>
            positions.Enqueue((x, y, z, motion.GetAxisState(MotionAxis.Z).Homed));
        var outputs = new ConcurrentQueue<OutputIo>();
        services.GetRequiredService<VirtualIoService>().OutputChanged += (output, _) => outputs.Enqueue(output);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = unit;
        await WaitUntilAsync(() => teaching.IsHomeAllowed);

        await teaching.HomeCommand.ExecuteAsync(null);

        Assert.Empty(outputs);
        var samples = positions.ToArray();
        var firstHorizontal = Array.FindIndex(samples, position => position.X != 10 || position.Y != 7);
        Assert.True(firstHorizontal > 0);
        Assert.Contains(samples.Take(firstHorizontal), position => position.Z == 0);
        Assert.All(samples.Skip(firstHorizontal), position =>
        {
            Assert.True(position.ZHomed);
            Assert.Equal(0, position.Z);
        });
        Assert.Equal((0, 0, 0), motion.Position);
        Assert.All(motion.Axes, axis => Assert.True(motion.GetAxisState(axis).Homed));
        var otherGroup = group == MotionGroup.BoltFastening
            ? MotionGroup.PcbPlacementHandler
            : MotionGroup.BoltFastening;
        var otherMotion = services.GetRequiredKeyedService<IXyMotion>(otherGroup);
        Assert.All(otherMotion.Axes, axis => Assert.False(otherMotion.GetAxisState(axis).Homed));
        Assert.False(state.IsHoming);
        Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
    }

    [Fact]
    public async Task InspectionTeachingIncludesCarrierTransferPositionsAndIo()
    {
        await using var services = CreateDisplayServices(out var feedback);
        var transferSettings = services.GetRequiredService<NgCarrierTransferSettings>();
        var motionSettings = services.GetRequiredService<InspectionGantrySettings>().Motion;
        motionSettings.HorizontalSpeed = 1_234;
        transferSettings.CarrierPickupPosition = null;
        transferSettings.WaitingPosition = null;
        var machine = services.GetRequiredService<MachineController>();
        var gantry = services.GetRequiredService<InspectionStation>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var inspectionMotion = teaching.Motion;
        Assert.DoesNotContain(HardwareArea.NgCarrierTransfer, teaching.TeachingUnits);
        Assert.Contains(teaching.FilteredPoints, point => point.Position.Target == TeachingTarget.DataMatrix);

        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;

        Assert.Same(inspectionMotion, teaching.Motion);
        Assert.Equal(MotionGroup.InspectionGantry, teaching.ActiveMotionGroup);
        var teachingTargets = new[]
        {
            TeachingTarget.InspectionWaiting, TeachingTarget.NgCarrierPickup, TeachingTarget.NgShuttlePlace,
        };
        Assert.Equal(
            teachingTargets.Order(),
            teaching.FilteredPoints.Where(point => point.Group == TeachingPointGroup.CarrierTransfer)
                .Select(point => point.Position.Target).Order());
        Assert.True(teaching.IsInspectionSelected);
        Assert.True(teaching.BoltPointEditorVisible);
        Assert.False(teaching.IsFasteningSelected);
        Assert.Contains(teaching.TeachingIoGroups, group => group.Area == HardwareArea.NgCarrierTransfer);
        Assert.Contains(teaching.TeachingIoGroups, group => group.Area == HardwareArea.NgShuttle);

        teaching.SelectedPoint = teaching.FilteredPoints.Single(
            point => point.Position.Target == TeachingTarget.NgCarrierPickup);
        Assert.False(teaching.SelectedPoint.Position.HasPosition);
        Assert.False(teaching.IsMoveToPointAllowed);

        foreach (var target in teachingTargets)
        {
            var point = teaching.FilteredPoints.Single(point => point.Position.Target == target);
            teaching.SelectedPoint = point;
            Assert.Equal(TeachMode.XYOnly, point.Position.Mode);
            var x = (point.Coordinates?.X ?? 0) + 1;
            var y = (point.Coordinates?.Y ?? 0) + 2;
            await gantry.MoveToAsync(new() { X = x, Y = y }, 10_000);
            await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            var saved = services.GetRequiredService<MachineStore>().LoadSettings().Get<NgCarrierTransferSettings>();
            var position = point.Position.Target switch
            {
                TeachingTarget.NgCarrierPickup => saved.CarrierPickupPosition!,
                TeachingTarget.InspectionWaiting => saved.WaitingPosition!,
                _ => saved.ShuttlePlacePosition,
            };
            Assert.Equal(x, position.X);
            Assert.Equal(y, position.Y);

            await gantry.MoveToAsync(new() { X = x + 5, Y = y + 5 }, 10_000);
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
            feedback.AxisMoves.Clear();
            await teaching.MoveToPointCommand.ExecuteAsync(null);
            Assert.Equal((x, y, 0), gantry.Motion.Feedback.Position);
            Assert.Empty(feedback.AxisMoves);
            Assert.Equal(motionSettings.HorizontalSpeed, feedback.LastMoveVelocity);
        }

        var beforeStep = gantry.Motion.Feedback.Position;
        teaching.StepDistance = 0.1;
        await WaitUntilAsync(() => teaching.IsStepXPlusAllowed);
        await teaching.StepCommand.ExecuteAsync(TeachingDirection.XPlus);
        Assert.Equal(teaching.JogSpeed, feedback.LastMoveVelocity);
        Assert.Equal(beforeStep.X + 0.1, gantry.Motion.Feedback.Position.X, 6);
        Assert.Equal(beforeStep.Y, gantry.Motion.Feedback.Position.Y);

        var shuttle = TeachingRows(teaching)[OutputIo.NgShuttleDown];
        await WaitUntilAsync(() => shuttle.IsToggleOutputAllowed);
        await shuttle.ToggleOutputCommand.ExecuteAsync(null);
        Assert.True(io.GetInput(InputIo.NgShuttleDown));
        await shuttle.ToggleOutputCommand.ExecuteAsync(null);
        Assert.True(io.GetInput(InputIo.NgShuttleUp));

        teaching.SelectedPoint = teaching.FilteredPoints.Single(
            point => point.Position.Target == TeachingTarget.DataMatrix);
        Assert.Same(inspectionMotion, teaching.Motion);
        Assert.Contains(OutputIo.NgShuttleDown, TeachingRows(teaching).Keys);
        Assert.Contains(teaching.TeachingIoGroups, group => group.Area == HardwareArea.NgShuttle);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeachingRechecksFeedbackBeforeJogOrSavingPosition(bool savePosition)
    {
        await using var services = CreateDisplayServices(out var feedback);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        teaching.SelectedPoint = teaching.FilteredPoints.Single(
            point => point.Position.Target == TeachingTarget.InspectionWaiting);
        await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
        var point = teaching.SelectedPoint;
        Assert.True(state.Alarm == MachineAlarm.None, state.AlarmDetail);
        var before = (point.Coordinates?.X, point.Coordinates?.Y, point.Coordinates?.Z);
        if (savePosition)
            feedback.BeforePositionRead = () => throw new IOException("Teaching feedback read failed.");
        else
            feedback.BeforeRead = () => throw new IOException("Teaching feedback read failed.");

        if (savePosition)
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        else
            await teaching.JogCommand.ExecuteAsync(TeachingDirection.XPlus);

        Assert.Equal(
            savePosition ? MachineAlarm.IoCommunication : MachineAlarm.Inspection,
            state.Alarm);
        Assert.Contains("Teaching feedback read failed.", state.AlarmDetail);
        Assert.Equal(before, (point.Coordinates?.X, point.Coordinates?.Y, point.Coordinates?.Z));
        Assert.False(teaching.Motion.IsMoving);
        Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
    }

    [Fact]
    public async Task StopDuringTeachingPositionReadDoesNotOverwriteThePoint()
    {
        await using var services = CreateDisplayServices(out var feedback);
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        teaching.SelectedPoint = teaching.FilteredPoints.Single(
            point => point.Position.Target == TeachingTarget.InspectionWaiting);
        var point = teaching.SelectedPoint;
        point.Teach(1, 2, 0);
        await services.GetRequiredService<InspectionStation>().MoveToAsync(new() { X = 3, Y = 4 }, 10_000);
        await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
        var stopped = false;
        feedback.BeforePositionRead = () =>
        {
            feedback.BeforePositionRead = null;
            stopped = true;
            machine.Stop();
        };

        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);

        Assert.True(stopped);
        Assert.Equal(1, point.Coordinates!.X);
        Assert.Equal(2, point.Coordinates.Y);
        Assert.Equal(MachineAlarm.None, services.GetRequiredService<MachineState>().Alarm);
        Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
    }

    [Theory]
    [InlineData(HardwareArea.InspectionGantry, InputIo.NgCarrierPickupUp, MachineAlarm.Inspection)]
    [InlineData(HardwareArea.PcbPlacementHandler, InputIo.PcbPlacementHandlerUp, MachineAlarm.PcbPlacement)]
    public async Task TeachingJogReportsALateCylinderInterlockWithoutMoving(
        HardwareArea unit,
        InputIo raised,
        MachineAlarm expectedAlarm)
    {
        await using var services = CreateServices(FlowSettings());
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        var state = services.GetRequiredService<MachineState>();
        var operations = services.GetRequiredService<OperationCancellation>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        if (unit == HardwareArea.PcbPlacementHandler)
            await services.GetRequiredService<PcbPlacer>().MoveAxisAsync(
                MotionAxis.Z, services.GetRequiredService<PcbPlacementHandlerSettings>().HandoffPosition.Z);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = unit;
        await WaitUntilAsync(() => teaching.IsJogXAllowed);
        var before = teaching.Motion.Feedback.Position;
        io.AutoResponseEnabled = false;
        void LoseCylinderFeedbackAfterAdmission()
        {
            if (!operations.HasActiveOperations)
                return;
            operations.ActivityChanged -= LoseCylinderFeedbackAfterAdmission;
            io.SetInput(raised, false);
        }

        operations.ActivityChanged += LoseCylinderFeedbackAfterAdmission;
        try
        {
            await teaching.JogCommand.ExecuteAsync(TeachingDirection.XPlus);
            Assert.Equal(expectedAlarm, state.Alarm);
            Assert.Contains(unit == HardwareArea.InspectionGantry ? "pickup" : "placement handler", state.AlarmDetail);
            Assert.Equal(before, teaching.Motion.Feedback.Position);
            Assert.False(teaching.Motion.Feedback.IsMoving);
            Assert.False(operations.HasActiveOperations);
        }
        finally
        {
            operations.ActivityChanged -= LoseCylinderFeedbackAfterAdmission;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task TeachingJogKeepsExclusiveControlUntilStopped()
    {
        await using var services = CreateServices(FlowSettings());
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var operations = services.GetRequiredService<OperationCancellation>();
        var motion = services.GetRequiredService<InspectionStation>().Motion.Feedback;
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.JogSpeed = 1;
        var jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.XPlus);
        try
        {
            await WaitUntilAsync(() => motion.IsMoving);
            Assert.True(operations.HasActiveOperations);
            using var secondOperation = operations.TryBegin();

            Assert.Null(secondOperation);
            Assert.False(jog.IsCompleted);
            Assert.True(motion.IsMoving);
            Assert.Equal(MachineAlarm.None, state.Alarm);
        }
        finally
        {
            teaching.JogStopCommand.Execute(null);
            await jog.WaitAsync(TimeSpan.FromSeconds(2));
        }

        Assert.False(motion.IsMoving);
        Assert.False(operations.HasActiveOperations);
    }

    [Theory]
    [InlineData(TeachingStopAction.Stop)]
    [InlineData(TeachingStopAction.ChangeUnit)]
    [InlineData(TeachingStopAction.Close)]
    public async Task TeachingStopReportsDriverCancellationFailureAndDrainsJog(TeachingStopAction action)
    {
        await using var services = CreateServices(FlowSettings());
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        await WaitUntilAsync(() => teaching.IsJogXAllowed);
        if (action == TeachingStopAction.Close)
        {
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            Assert.True(teaching.Inspection.IsLiveView);
        }
        var motion = teaching.Motion.Feedback;
        // Simulate a native STOP failure in the cancellation callback without loading the SDK.
        var viewCancellation = (CancellationTokenSource)typeof(TeachingViewModel)
            .GetField("_viewCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(teaching)!;
        var viewToken = viewCancellation.Token;
        var stopError = new MotionException("Stop axes", new IOException("Axis STOP write failed."));
        using var registration = viewToken.Register(() => throw stopError);
        var jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.XPlus);
        await WaitUntilAsync(() => motion.IsMoving);
        try
        {
            var failure = await Record.ExceptionAsync(async () =>
            {
                if (action == TeachingStopAction.Close)
                    await teaching.ShutdownAsync();
                else if (action == TeachingStopAction.ChangeUnit)
                    teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
                else
                    teaching.JogStopCommand.Execute(null);
            });
            await jog.WaitAsync(TimeSpan.FromSeconds(2));
            if (action == TeachingStopAction.Close)
            {
                var failures = Assert.IsType<AggregateException>(failure).Flatten().InnerExceptions;
                Assert.Contains(stopError, failures);
                Assert.False(teaching.Inspection.IsLiveView);
            }
            else
            {
                Assert.Null(failure);
                Assert.Equal(MachineAlarm.StopFailed, state.Alarm);
                Assert.Contains(stopError.ToString(), state.AlarmDetail);
            }
            Assert.False(motion.IsMoving);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            registration.Dispose();
            teaching.JogStopCommand.Execute(null);
            await jog;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(TeachingDirection.XPlus, MotionAxis.X, 10.1, 20)]
    [InlineData(TeachingDirection.YPlus, MotionAxis.Y, 10, 20.1)]
    public async Task InspectionTeachingStepMovesOnlyTheSelectedAxis(
        TeachingDirection direction,
        MotionAxis expectedAxis,
        double x,
        double y)
    {
        await using var services = CreateDisplayServices(out var feedback);
        var machine = services.GetRequiredService<MachineController>();
        var gantry = services.GetRequiredService<InspectionStation>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        await gantry.MoveToAsync(new() { X = 10, Y = 20 }, 10_000);
        teaching.StepDistance = 0.1;
        await WaitUntilAsync(() => teaching.IsStepAllowed(direction));

        await teaching.StepCommand.ExecuteAsync(direction);

        Assert.Equal(expectedAxis, feedback.LastMovedAxis);
        Assert.Equal((x, y, 0), gantry.Motion.Feedback.Position);

        await services.GetRequiredService<IIoService>()
            .SetOutputAndWaitAsync(OutputIo.NgCarrierPickupDown, true);
        await WaitUntilAsync(() => !teaching.IsStepAllowed(direction));
        await Assert.ThrowsAsync<MotionInterlockException>(
            () => gantry.MoveAxisAsync(MotionAxis.X, 30, 1_000));
        Assert.Equal((x, y, 0), gantry.Motion.Feedback.Position);
    }

    [Theory]
    [InlineData(MotionGroup.PcbSupply)]
    [InlineData(MotionGroup.PcbPlacementHandler)]
    [InlineData(MotionGroup.InspectionGantry)]
    public async Task TeachingJogStopsWhenTeachingContextChanges(MotionGroup group)
    {
        await using var services = CreateServices(FlowSettings());
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        if (group == MotionGroup.PcbPlacementHandler)
            await services.GetRequiredService<PcbPlacer>().MoveAxisAsync(
                MotionAxis.Z, services.GetRequiredService<PcbPlacementHandlerSettings>().HandoffPosition.Z);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = group switch
        {
            MotionGroup.PcbSupply => HardwareArea.PcbSupply,
            MotionGroup.PcbPlacementHandler => HardwareArea.PcbPlacementHandler,
            _ => HardwareArea.InspectionGantry,
        };
        var feedback = group switch
        {
            MotionGroup.PcbSupply => services.GetRequiredService<PcbSupplier>().Motion.Feedback,
            MotionGroup.PcbPlacementHandler => services.GetRequiredService<PcbPlacer>().Motion.Feedback,
            _ => services.GetRequiredService<InspectionStation>().Motion.Feedback,
        };

        teaching.JogSpeed = 1;
        Action[] stops = [
            () => teaching.JogStopCommand.Execute(null),
            () => teaching.SelectedPoint = teaching.FilteredPoints.First(point => point != teaching.SelectedPoint),
            teaching.Deactivate,
            machine.Stop,
            () => io.SetInput(InputIo.AutoMode, false),
        ];
        foreach (var stop in stops)
        {
            await WaitUntilAsync(() => teaching.IsJogXAllowed);
            var jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.XPlus);
            try
            {
                Assert.True(feedback.IsMoving);
                Assert.False(jog.IsCompleted);
                stop();
                await jog.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(feedback.IsMoving);
                await WaitUntilAsync(
                    () => !services.GetRequiredService<OperationCancellation>().HasActiveOperations);
                Assert.Equal(MachineAlarm.None, services.GetRequiredService<MachineState>().Alarm);
            }
            finally
            {
                machine.Stop();
                await jog.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
    }

    [Theory]
    [InlineData(FasteningHead.Shooting, HeatSinkSlot.HeatSink1, 280, 410, 12)]
    [InlineData(FasteningHead.Pickup, HeatSinkSlot.HeatSink2, -30, 240, 16)]
    public async Task InspectionRecordedBoltKeepsIndependentFasteningXyAndUsesHeadStartZ(
        FasteningHead head, HeatSinkSlot heatSink, double expectedX, double expectedY, double expectedZ)
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        settings.Units.BoltFastening = true;
        settings.BoltFastening.ShootingHead = new()
        {
            FasteningZ = 12,
        };
        settings.BoltFastening.PickupHead = new()
        {
            FasteningZ = 16,
        };
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        teaching.SelectedPcb = heatSink;
        TeachVirtualFiducials(teaching.Recipes.Current.BoltInspection.GetFiducials(heatSink));
        teaching.NewFasteningHead = head;
        await teaching.Inspection.MoveToAsync(new() { X = 110, Y = 220 });
        await WaitUntilAsync(() => teaching.IsAddBoltPointAllowed);
        await teaching.AddBoltPointCommand.ExecuteAsync(null);
        var bolt = teaching.SelectedPoint!.Position.Bolt!;
        Assert.NotEqual(Guid.Empty, bolt.Id);
        Assert.Null(bolt.FasteningX);
        Assert.Null(bolt.FasteningY);
        var saved = services.GetRequiredService<MachineStore>().LoadRecipe(teaching.RecipeEditor.ActiveName);
        var savedBolt = Assert.Single(saved.Pcb.BoltPoints);
        Assert.Null(savedBolt.FasteningX);
        Assert.Null(savedBolt.FasteningY);
        await teaching.AddBoltPointCommand.ExecuteAsync(null);
        var temporaryBolt = teaching.SelectedPoint!.Position.Bolt!;
        Assert.NotEqual(Guid.Empty, temporaryBolt.Id);
        Assert.NotEqual(bolt.Id, temporaryBolt.Id);
        teaching.RemoveBoltPointCommand.Execute(null);
        await teaching.AddBoltPointCommand.ExecuteAsync(null);
        var replacement = teaching.SelectedPoint!.Position.Bolt!;
        Assert.NotEqual(Guid.Empty, replacement.Id);
        Assert.NotEqual(bolt.Id, replacement.Id);
        Assert.NotEqual(temporaryBolt.Id, replacement.Id);
        teaching.RemoveBoltPointCommand.Execute(null);
        Assert.Same(bolt, Assert.Single(teaching.Recipes.Current.Pcb.BoltPoints));
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt == bolt);
        await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        Assert.Null(teaching.CameraError);
        Assert.Equal((110d, 220d), (bolt.X, bolt.Y));

        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;

        var position = teaching.SelectedPoint!;
        Assert.Contains(position, teaching.FilteredPoints);
        Assert.Equal(TeachingTarget.BoltPosition, position.Position.Target);
        Assert.Same(bolt, position.Position.Bolt);
        Assert.False(position.Position.HasPosition);
        Assert.Null(position.Coordinates);
        Assert.False(teaching.IsMoveToPointAllowed);
        var fastening = services.GetRequiredService<BoltFasteningStation>();
        await fastening.MoveToXYAsync(expectedX, expectedY);
        await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        Assert.True(position.Position.HasPosition);
        Assert.Equal((expectedX, expectedY, expectedZ), (position.Coordinates!.X, position.Coordinates.Y, position.Coordinates.Z));
        Assert.False(teaching.IsAddBoltPointAllowed);
        Assert.False(teaching.IsRemoveBoltPointAllowed);

        await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
        await teaching.MoveToPointCommand.ExecuteAsync(null);
        Assert.Equal((expectedX, expectedY, expectedZ), fastening.Motion.Feedback.Position);

        expectedX += 0.25;
        expectedY -= 0.5;
        await fastening.MoveToXYAsync(expectedX, expectedY);
        await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        Assert.Equal((110d, 220d), (bolt.X, bolt.Y));
        var headSettings = head == FasteningHead.Pickup
            ? settings.BoltFastening.PickupHead : settings.BoltFastening.ShootingHead;
        Assert.Equal(expectedZ, headSettings.FasteningZ);
        Assert.Equal((expectedX, expectedY, expectedZ), (position.Coordinates!.X, position.Coordinates.Y, position.Coordinates.Z));
        await teaching.SaveCommand.ExecuteAsync(null);
        Assert.Null(teaching.SaveError);
        Assert.Null(teaching.RecipeEditor.Error);
        var recipeBefore = JsonSerializer.Serialize(teaching.Recipes.Current);

        await teaching.MoveToPointCommand.ExecuteAsync(null);
        Assert.Equal((expectedX, expectedY, expectedZ), fastening.Motion.Feedback.Position);
        var automaticTarget = settings.BoltFastening.GetBoltPosition(bolt);
        Assert.Equal((expectedX, expectedY, expectedZ), (automaticTarget.X, automaticTarget.Y, automaticTarget.Z));

        teaching.SelectedPoint = teaching.FilteredPoints.Single(
            point => point.Position.Target == (head == FasteningHead.Shooting
                ? TeachingTarget.ShootingHeadFasteningZ : TeachingTarget.PickupHeadFasteningZ));
        teaching.SelectedPoint = position;
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        Assert.Same(bolt, teaching.SelectedPoint!.Position.Bolt);
        Assert.Equal(TeachingTarget.BoltReference, teaching.SelectedPoint.Position.Target);
        Assert.Equal((110d, 220d), (teaching.SelectedPoint.Coordinates!.X, teaching.SelectedPoint.Coordinates!.Y));

        var recipes = services.GetRequiredService<RecipeManager>();
        await recipes.LoadAsync(teaching.RecipeEditor.ActiveName);
        teaching.SelectedPcb = heatSink;
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        var loaded = teaching.SelectedPoint!;
        Assert.Equal(TeachingTarget.BoltPosition, loaded.Position.Target);
        Assert.Equal(head, loaded.Position.Bolt!.Head);
        Assert.Equal((expectedX, expectedY, expectedZ), (loaded.Coordinates!.X, loaded.Coordinates.Y, loaded.Coordinates.Z));
        Assert.Equal(recipeBefore, JsonSerializer.Serialize(recipes.Current));

        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        teaching.CarrierImages = await services.GetRequiredService<InspectionImageLoader>().LoadRecipeAsync(recipes.Current);
        var previousImage = RecordedImage(teaching);
        await teaching.Inspection.MoveToAsync(new() { X = 120, Y = 230 });
        await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        Assert.Null(teaching.CameraError);
        Assert.NotSame(previousImage, RecordedImage(teaching));
        var rerecorded = teaching.SelectedPoint!.Position.Bolt!;
        Assert.Equal((110d, 220d), (rerecorded.X, rerecorded.Y));
        Assert.Equal((expectedX, expectedY), (rerecorded.FasteningX, rerecorded.FasteningY));
        await recipes.LoadAsync(teaching.RecipeEditor.ActiveName);
        teaching.SelectedPcb = heatSink;
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        var independent = teaching.SelectedPoint!;
        Assert.Equal((expectedX, expectedY, expectedZ), (independent.Coordinates!.X, independent.Coordinates.Y, independent.Coordinates.Z));
        await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
        await teaching.MoveToPointCommand.ExecuteAsync(null);
        Assert.Equal((expectedX, expectedY, expectedZ), fastening.Motion.Feedback.Position);

        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        await WaitUntilAsync(() => teaching.IsRemoveBoltPointAllowed);
        teaching.RemoveBoltPointCommand.Execute(null);
        Assert.Empty(recipes.Current.Pcb.BoltPoints);
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        Assert.DoesNotContain(teaching.FilteredPoints, point => point.Position.Target == TeachingTarget.BoltPosition);
        await machine.ShutdownAsync();
    }

    [Fact]
    public async Task AddingAndDeletingInspectionBoltsKeepsImagesAndCoordinatesLinked()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var camera = services.GetRequiredService<VirtualCamera>();
        var store = services.GetRequiredService<MachineStore>();
        TeachVirtualFiducials(teaching.Recipes.Current.BoltInspection.Fiducials1);
        TeachVirtualFiducials(teaching.Recipes.Current.BoltInspection.Fiducials2);
        teaching.Inspection.Motion.Feedback.PositionChanged += (x, y, z) =>
        {
            if ((x, y) is (2, 2) or (38, 28))
                camera.SourceImage = null;
        };
        camera.SourceImage = new(2, 2, 6, Enumerable.Repeat((byte)11, 12).ToArray());
        await teaching.Inspection.MoveToAsync(new() { X = 17, Y = 29 });
        await WaitUntilAsync(() => teaching.IsAddBoltPointAllowed);
        teaching.LiveLightLevel = 67;
        await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
        try
        {
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
            var first = teaching.SelectedPoint!.Position.Bolt!;
            Assert.True(teaching.Inspection.IsLiveView);
            Assert.Equal(67, teaching.LiveLightLevel);
            Assert.NotNull(RecordedImage(teaching));
            Assert.Equal((17d, 29d), (first.X, first.Y));
            Assert.Equal(67, first.LightLevel);
            var firstImage = RecordedImage(teaching)!;
            var firstPng = store.LoadRecipeImage(teaching.RecipeEditor.ActiveName, firstImage.Metadata.Number);

            camera.SourceImage = new(2, 2, 6, Enumerable.Repeat((byte)22, 12).ToArray());
            await teaching.Inspection.MoveToAsync(new() { X = 41, Y = 53 });
            await WaitUntilAsync(() => teaching.IsAddBoltPointAllowed);
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
            var second = teaching.SelectedPoint!.Position.Bolt!;
            var secondImage = RecordedImage(teaching)!;
            Assert.NotSame(first, second);
            Assert.Equal((41d, 53d), (second.X, second.Y));
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt == first);
            Assert.Same(firstImage, RecordedImage(teaching));
            Assert.True(teaching.Inspection.IsLiveView);
            Assert.Equal(67, teaching.LiveLightLevel);

            teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
            Assert.True(teaching.Inspection.IsLiveView);
            Assert.Equal(67, teaching.LiveLightLevel);
            camera.SourceImage = new(2, 2, 6, Enumerable.Repeat((byte)33, 12).ToArray());
            await teaching.Inspection.MoveToAsync(new() { X = 65, Y = 77 });
            await WaitUntilAsync(() => teaching.IsAddBoltPointAllowed);
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
            var third = teaching.SelectedPoint!.Position.Bolt!;
            var thirdImage = RecordedImage(teaching)!;
            var thirdPng = store.LoadRecipeImage(teaching.RecipeEditor.ActiveName, thirdImage.Metadata.Number);

            // Delete the middle image; the other PCB and first bolt keep their own pixels and XY.
            teaching.SelectedPcb = HeatSinkSlot.HeatSink1;
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt == second);
            teaching.RemoveBoltPointCommand.Execute(null);
            await teaching.SaveCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            Assert.DoesNotContain(teaching.CarrierImages, image => image.Metadata.BoltId == second.Id);
            Assert.Equal(firstPng, store.LoadRecipeImage(teaching.RecipeEditor.ActiveName, firstImage.Metadata.Number));
            Assert.Equal(thirdPng, store.LoadRecipeImage(teaching.RecipeEditor.ActiveName, thirdImage.Metadata.Number));
            Assert.Throws<FileNotFoundException>(() => store.LoadRecipeImage(
                teaching.RecipeEditor.ActiveName, secondImage.Metadata.Number));
            Assert.Equal((17d, 29d), (first.X, first.Y));
            Assert.Equal((65d, 77d), (third.X, third.Y));

            // Reusing a deleted image number must still capture new pixels and assign a new bolt ID.
            teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt == third);
            Assert.Same(thirdImage, RecordedImage(teaching));
            teaching.RemoveBoltPointCommand.Execute(null);
            camera.SourceImage = new(2, 2, 6, Enumerable.Repeat((byte)44, 12).ToArray());
            await teaching.Inspection.MoveToAsync(new() { X = 81, Y = 93 });
            await WaitUntilAsync(() => teaching.IsAddBoltPointAllowed);
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
            var replacement = teaching.SelectedPoint!.Position.Bolt!;
            var replacementImage = RecordedImage(teaching)!;
            Assert.Equal(secondImage.Metadata.Number, replacementImage.Metadata.Number);
            Assert.NotEqual(second.Id, replacement.Id);
            Assert.NotEqual(third.Id, replacement.Id);
            Assert.Equal((81d, 93d), (replacement.X, replacement.Y));
            Assert.True(teaching.Inspection.IsLiveView);

            await teaching.RecipeEditor.LoadCommand.ExecuteAsync(teaching.RecipeEditor.ActiveName);
            Assert.Null(teaching.RecipeEditor.Error);
            var saved = teaching.Recipes.Current;
            Assert.Equal(new[] { first.Id, replacement.Id }, saved.Pcb.BoltPoints.Select(bolt => bolt.Id));
            Assert.Equal(2, saved.CarrierImages.Count);
            teaching.CarrierImages = await services.GetRequiredService<InspectionImageLoader>().LoadRecipeAsync(saved);
            foreach (var (bolt, pixels) in new[] { (first, (byte)11), (replacement, (byte)44) })
            {
                teaching.SelectedPcb = bolt.HeatSink;
                teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt?.Id == bolt.Id);
                Assert.Equal((bolt.X, bolt.Y), (teaching.SelectedPoint.Position.Bolt!.X, teaching.SelectedPoint.Position.Bolt.Y));
                Assert.Equal(pixels, Assert.Single(InspectionPreviewViewModel.CreateFrame(RecordedImage(teaching)!.Image!).Pixels.Distinct()));
            }
            Assert.Throws<FileNotFoundException>(() => store.LoadRecipeImage(saved.Name, thirdImage.Metadata.Number));

            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
            await WaitUntilAsync(() => !teaching.Inspection.IsLiveView);
        }
        finally
        {
            await teaching.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task LiveDataMatrixInspectionReadsDisplayedFrameWithoutMovingOrSaving()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var camera = services.GetRequiredService<VirtualCamera>();
        var motion = services.GetRequiredKeyedService<VirtualMotionService>(MotionGroup.InspectionGantry);
        var recipe = teaching.Recipes.Current;
        recipe.CarrierImages = [new()
        {
            Number = 1, IsBarcode = true, HeatSink = HeatSinkSlot.HeatSink1,
            Center = new() { X = 10, Y = 17 }, Region = new(180, 40, 80, 80),
        }];
        camera.SourceImage = VirtualImageFactory.CreateInspection((10, 17, 0), [],
            [new(new() { X = 13, Y = 15 }, 4, 4, "PCB-000123")]);
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        teaching.Activate();
        try
        {
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.DataMatrix);
            var original = JsonSerializer.Serialize(recipe);
            var position = motion.Position;
            Assert.False(teaching.InspectDataMatrixCommand.CanExecute(null));
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => teaching.InspectDataMatrixCommand.CanExecute(null));
            Assert.Equal(new System.Windows.Rect(180, 40, 80, 80), teaching.LiveDataMatrixRegion);
            camera.SourceImage = VirtualImageFactory.CreateInspection((0, 0, 0), [], []);
            await teaching.InspectDataMatrixCommand.ExecuteAsync(null);
            Assert.Null(teaching.InspectionTestError);
            Assert.Equal("PCB-000123", teaching.DataMatrixTestResult);
            Assert.True(camera.IsLiveView);

            teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
            Assert.Null(teaching.DataMatrixTestResult);
            Assert.Equal(new System.Windows.Rect(130, 90, 60, 60), teaching.LiveDataMatrixRegion);
            await teaching.InspectDataMatrixCommand.ExecuteAsync(null);
            Assert.Equal(string.Empty, teaching.DataMatrixTestResult);
            Assert.Null(teaching.InspectionTestError);
            Assert.True(camera.IsLiveView);
            Assert.Equal(position, motion.Position);
            Assert.Equal(original, JsonSerializer.Serialize(recipe));
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            Assert.False(teaching.InspectDataMatrixCommand.CanExecute(null));
            Assert.Null(teaching.DataMatrixTestResult);
        }
        finally
        {
            await teaching.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GantryCaptureSavesImageAndLightWithoutChangingPositionOrRoiOrStoppingLive(bool barcode)
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        TeachVirtualFiducials(teaching.Recipes.Current.BoltInspection.Fiducials1);
        await teaching.Inspection.MoveToAsync(new() { X = 17, Y = 29 });
        await WaitUntilAsync(() => teaching.IsAddBoltPointAllowed);
        if (barcode)
        {
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.DataMatrix);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        }
        else
        {
            teaching.NewFasteningHead = FasteningHead.Pickup;
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
        }
        var original = RecordedImage(teaching)!;
        var editor = services.GetRequiredService<InspectionTeachingViewModel>();
        await editor.RefreshImagesCommand.ExecuteAsync(null);
        editor.SelectedPoint = editor.Points.Single(point => point.HeatSink == teaching.SelectedPcb
            && point.Bolt?.Id == teaching.SelectedPoint!.Position.Bolt?.Id);
        var previousEditorImage = editor.Preview.Image;
        var region = new PixelRegion(2, 3, 10, 12);
        original.Metadata.Region = region;
        editor.SelectedPoint!.Metadata!.Region = region;
        var bolt = teaching.SelectedPoint!.Position.Bolt;
        var originalBoltPosition = (bolt?.X, bolt?.Y);
        var originalFasteningPosition = (bolt?.FasteningX, bolt?.FasteningY);
        await teaching.Inspection.MoveToAsync(new() { X = 41, Y = 53 });
        var recipeBeforePreview = JsonSerializer.Serialize(teaching.Recipes.Current);
        teaching.LiveLightLevel = 67;
        Assert.Equal(recipeBeforePreview, JsonSerializer.Serialize(teaching.Recipes.Current));
        await teaching.ToggleLiveViewCommand.ExecuteAsync(null);

        await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);

        Assert.Null(teaching.CameraError);
        Assert.Null(teaching.RecipeEditor.Error);
        Assert.True(teaching.Inspection.IsLiveView);
        var captured = RecordedImage(teaching)!;
        Assert.NotSame(original.Image, captured.Image);
        Assert.Equal((17d, 29d), (teaching.SelectedPoint!.Coordinates!.X, teaching.SelectedPoint.Coordinates.Y));
        Assert.Equal(originalBoltPosition, (bolt?.X, bolt?.Y));
        Assert.Equal(originalFasteningPosition, (bolt?.FasteningX, bolt?.FasteningY));
        Assert.Equal(region, captured.Metadata.Region);
        await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
        Assert.Same(captured.Image, teaching.CameraImage);

        editor.Activate();
        await editor.RefreshImagesCommand.ExecutionTask!;
        Assert.Null(editor.Error);
        Assert.NotSame(previousEditorImage, editor.Preview.Image);
        var loaded = Assert.Single(editor.Points, point => point.Metadata is not null);
        Assert.Equal(region, loaded.Metadata!.Region);
        Assert.Equal((17d, 29d), (loaded.Position!.X, loaded.Position!.Y));
        Assert.Equal(67, barcode ? editor.DataMatrix!.LightLevel : editor.SelectedPoint!.Bolt!.LightLevel);
        Assert.NotNull(captured.Image);
        Assert.Equal(captured.Image.PixelWidth, editor.Preview.Image!.PixelWidth);
        var recordedPoint = teaching.SelectedPoint;
        teaching.LiveLightLevel = 99;
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.NgCarrierPickup);
        teaching.SelectedPoint = recordedPoint;
        Assert.Equal(67, teaching.LiveLightLevel);
        await machine.ShutdownAsync();
    }

    [Fact]
    public async Task CaptureAddsMissingReferenceImageToAnAlreadyTaughtBolt()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var recipe = services.GetRequiredService<RecipeManager>().Current;
        var bolt = new BoltPoint { X = 17, Y = 29, FasteningX = 70, FasteningY = 80 };
        recipe.Pcb.BoltPoints.Add(bolt);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        await machine.InitializeAsync();
        try
        {
            await machine.HomeAsync(CancellationToken.None);
            teaching.Activate();
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt == bolt);
            await teaching.Inspection.MoveToAsync(new() { X = 31, Y = 42 });
            await WaitUntilAsync(() => teaching.TeachCurrentPositionCommand.CanExecute(null));
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.CameraError);
            Assert.NotNull(RecordedImage(teaching)?.Image);
            var stored = services.GetRequiredService<MachineStore>().LoadRecipe(recipe.Name);
            var storedBolt = Assert.Single(stored.Pcb.BoltPoints, point => point.Id == bolt.Id);
            Assert.Equal((17d, 29d, 70d, 80d), (storedBolt.X, storedBolt.Y, storedBolt.FasteningX, storedBolt.FasteningY));
            Assert.Single(stored.CarrierImages, image => image.BoltId == bolt.Id);
        }
        finally
        {
            await teaching.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task InspectionTeachingReordersFasteningWithinEachHeadAndSavesWithoutChangingInspectionOrder()
    {
        await using var services = CreateServices(FlowSettings());
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var recipes = services.GetRequiredService<RecipeManager>();
        TeachVirtualFiducials(recipes.Current.BoltInspection.Fiducials1);
        TeachVirtualFiducials(recipes.Current.BoltInspection.Fiducials2);
        var shooting1 = new BoltPoint();
        var pickup1 = new BoltPoint { Head = FasteningHead.Pickup };
        var shooting2 = new BoltPoint();
        var pickup2 = new BoltPoint { Head = FasteningHead.Pickup };
        var otherShooting = new BoltPoint { HeatSink = HeatSinkSlot.HeatSink2 };
        var otherPickup = new BoltPoint { HeatSink = HeatSinkSlot.HeatSink2, Head = FasteningHead.Pickup };
        recipes.Current.Pcb.BoltPoints = [shooting1, pickup1, shooting2, pickup2, otherShooting, otherPickup];
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        Assert.Equal(shooting1.Id, teaching.SelectedPoint!.Position.Bolt!.Id);
        Assert.False(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        Assert.False(teaching.MoveFasteningLaterCommand.CanExecute(null));
        teaching.MoveFasteningLaterCommand.Execute(null);
        Assert.Empty(recipes.Current.Pcb.FasteningOrder);
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        teaching.Activate();
        Assert.False(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        Assert.True(teaching.MoveFasteningLaterCommand.CanExecute(null));
        var earlierUpdates = 0;
        var laterUpdates = 0;
        teaching.MoveFasteningEarlierCommand.CanExecuteChanged += (_, _) => earlierUpdates++;
        teaching.MoveFasteningLaterCommand.CanExecuteChanged += (_, _) => laterUpdates++;
        teaching.MoveFasteningLaterCommand.Execute(null);
        Assert.Equal(shooting1.Id, teaching.SelectedPoint!.Position.Bolt!.Id);
        Assert.True(earlierUpdates > 0);
        Assert.True(laterUpdates > 0);
        Assert.Same(shooting1, teaching.SelectedPoint!.Position.Bolt);
        Assert.Equal(TeachingTarget.BoltReference, teaching.SelectedPoint.Position.Target);
        Assert.Equal(TeachingPointGroup.ShootingFastening, teaching.SelectedPoint.Group);
        teaching.SelectedPoint.BoltName = "Selected shooting bolt";
        Assert.Equal("Selected shooting bolt", shooting1.Name);
        Assert.True(string.IsNullOrEmpty(shooting2.Name));
        Assert.Equal(new[] { shooting2.Id, shooting1.Id, pickup1.Id, pickup2.Id },
            teaching.FilteredPoints.Where(point => point.Position.Bolt is not null).Select(point => point.Position.Bolt!.Id));
        Assert.True(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        Assert.False(teaching.MoveFasteningLaterCommand.CanExecute(null)); // End of this PCB's shooting group.
        teaching.MoveFasteningLaterCommand.Execute(null);
        Assert.Equal(new[] { shooting2.Id, shooting1.Id, otherShooting.Id, pickup1.Id, pickup2.Id, otherPickup.Id },
            recipes.Current.Pcb.FasteningOrder);

        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.DataMatrix);
        Assert.False(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        Assert.False(teaching.MoveFasteningLaterCommand.CanExecute(null));
        teaching.MoveFasteningLaterCommand.Execute(null);
        Assert.Equal(new[] { shooting2.Id, shooting1.Id, otherShooting.Id, pickup1.Id, pickup2.Id, otherPickup.Id },
            recipes.Current.Pcb.FasteningOrder);

        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt == pickup1);
        Assert.False(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt == pickup2);
        Assert.Equal(pickup2.Id, teaching.SelectedPoint.Position.Bolt!.Id);
        teaching.MoveFasteningEarlierCommand.Execute(null);
        Assert.Equal(new[] { shooting2.Id, shooting1.Id, otherShooting.Id, pickup2.Id, pickup1.Id, otherPickup.Id },
            recipes.Current.Pcb.FasteningOrder);
        Assert.Equal(new[] { shooting1, pickup1, shooting2, pickup2, otherShooting, otherPickup }, recipes.Current.Pcb.BoltPoints);
        teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
        Assert.Equal(new[] { otherShooting.Id, otherPickup.Id },
            teaching.FilteredPoints.Where(point => point.Position.Bolt is not null).Select(point => point.Position.Bolt!.Id));
        Assert.False(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        Assert.False(teaching.MoveFasteningLaterCommand.CanExecute(null));
        teaching.MoveFasteningEarlierCommand.Execute(null); // Cannot cross the PCB boundary.
        teaching.SelectedPoint = teaching.FilteredPoints.Where(point => point.Position.Bolt is not null).Last();
        Assert.False(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        Assert.False(teaching.MoveFasteningLaterCommand.CanExecute(null));
        teaching.MoveFasteningEarlierCommand.Execute(null);
        Assert.Equal(new[] { shooting2.Id, shooting1.Id, otherShooting.Id, pickup2.Id, pickup1.Id, otherPickup.Id },
            recipes.Current.Pcb.FasteningOrder);

        Assert.True(await teaching.RecipeEditor.SaveAsync());
        var name = recipes.Current.Name;
        recipes.Current.Pcb.FasteningOrder.Clear();
        await teaching.RecipeEditor.LoadCommand.ExecuteAsync(name);
        Assert.Null(teaching.RecipeEditor.Error);
        Assert.Equal(new[] { shooting2.Id, shooting1.Id, pickup2.Id, pickup1.Id },
            teaching.FilteredPoints.Where(point => point.Position.Bolt is not null).Select(point => point.Position.Bolt!.Id));
        Assert.Equal(new[] { shooting1.Id, pickup1.Id, shooting2.Id, pickup2.Id, otherShooting.Id, otherPickup.Id },
            recipes.Current.Pcb.BoltPoints.Select(bolt => bolt.Id));

        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt?.Id == shooting1.Id);
        Assert.Equal("Selected shooting bolt", teaching.SelectedPoint.BoltName);
        Assert.True(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        Assert.False(teaching.MoveFasteningLaterCommand.CanExecute(null));
        Assert.True(teaching.IsRemoveBoltPointAllowed);
        teaching.RemoveBoltPointCommand.Execute(null);
        Assert.DoesNotContain(shooting1.Id, recipes.Current.Pcb.FasteningOrder);
        teaching.NewFasteningHead = FasteningHead.Shooting;
        await teaching.AddBoltPointCommand.ExecuteAsync(null);
        var addedId = teaching.SelectedPoint!.Position.Bolt!.Id;
        Assert.NotEqual(shooting1.Id, addedId);
        Assert.False(teaching.SelectedPoint.Position.Bolt!.IsFasteningPositionDefined);
        teaching.NewFasteningHead = FasteningHead.Pickup;
        await teaching.AddBoltPointCommand.ExecuteAsync(null);
        var addedPickupId = teaching.SelectedPoint!.Position.Bolt!.Id;
        var expectedOrder = new[] { shooting2.Id, addedId, pickup2.Id, pickup1.Id, addedPickupId };
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        Assert.Equal(addedPickupId, teaching.SelectedPoint!.Position.Bolt!.Id);
        Assert.Equal(expectedOrder, teaching.FilteredPoints
            .Where(point => point.Position.Target == TeachingTarget.BoltPosition).Select(point => point.Position.Bolt!.Id));
        Assert.True(await teaching.RecipeEditor.SaveAsync());
        await teaching.RecipeEditor.LoadCommand.ExecuteAsync(name);
        Assert.Null(teaching.RecipeEditor.Error);
        Assert.Equal(expectedOrder, teaching.FilteredPoints
            .Where(point => point.Position.Target == TeachingTarget.BoltPosition).Select(point => point.Position.Bolt!.Id));
        Assert.DoesNotContain(shooting1.Id, recipes.Current.Pcb.FasteningOrder);
        Assert.Equal(new[] { pickup1.Id, shooting2.Id, pickup2.Id, addedId, addedPickupId },
            recipes.Current.Pcb.BoltPoints.Where(point => point.HeatSink == HeatSinkSlot.HeatSink1).Select(bolt => bolt.Id));

        // The production inspection order is unchanged; deleting the last bolt leaves a non-bolt selection.
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        foreach (var bolt in recipes.Current.Pcb.BoltPoints.ToArray())
        {
            teaching.SelectedPcb = bolt.HeatSink;
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt?.Id == bolt.Id);
            teaching.RemoveBoltPointCommand.Execute(null);
            Assert.DoesNotContain(bolt.Id, recipes.Current.Pcb.FasteningOrder);
        }
        Assert.DoesNotContain(teaching.FilteredPoints, point => point.Position.Bolt is not null);
        Assert.Null(teaching.SelectedPoint?.Position.Bolt);
        Assert.False(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        Assert.False(teaching.MoveFasteningLaterCommand.CanExecute(null));
        Assert.True(await teaching.RecipeEditor.SaveAsync());
        await teaching.RecipeEditor.LoadCommand.ExecuteAsync(name);
        Assert.Null(teaching.RecipeEditor.Error);
        Assert.Empty(recipes.Current.Pcb.BoltPoints);
        Assert.Empty(recipes.Current.Pcb.FasteningOrder);
        await teaching.AddBoltPointCommand.ExecuteAsync(null);
        var recreated = Assert.Single(teaching.FilteredPoints, point => point.Position.Bolt is not null);
        Assert.DoesNotContain(recreated.Position.Bolt!.Id, expectedOrder);
        Assert.Same(recreated, teaching.SelectedPoint);
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        Assert.Same(recreated.Position.Bolt, teaching.SelectedPoint!.Position.Bolt);
        Assert.False(teaching.MoveFasteningEarlierCommand.CanExecute(null));
        Assert.False(teaching.MoveFasteningLaterCommand.CanExecute(null));
        teaching.Deactivate();
        await services.GetRequiredService<MachineController>().ShutdownAsync();
    }

    [Fact]
    public async Task FailedOrCancelledBoltRecordingKeepsCoordinatesAndImageTogether()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        TeachVirtualFiducials(teaching.Recipes.Current.BoltInspection.Fiducials1);
        teaching.NewFasteningHead = FasteningHead.Pickup;
        await WaitUntilAsync(() => teaching.IsAddBoltPointAllowed);
        await teaching.AddBoltPointCommand.ExecuteAsync(null);
        var original = RecordedImage(teaching)!;
        var recipeBefore = JsonSerializer.Serialize(teaching.Recipes.Current);
        var store = services.GetRequiredService<MachineStore>();
        var imageBefore = store.LoadRecipeImage(teaching.RecipeEditor.ActiveName, original.Metadata.Number);
        await services.GetRequiredService<InspectionStation>().MoveToAsync(new() { X = 17, Y = 29 });
        using var connection = new SqliteConnection($"Data Source={store.DatabaseFile}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER FailBoltImage BEFORE INSERT ON RecipeImages BEGIN SELECT RAISE(ABORT, 'bolt image write failed'); END";
        command.ExecuteNonQuery();

        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);

        Assert.Contains("bolt image write failed", teaching.RecipeEditor.Error);
        Assert.Contains("bolt image write failed", teaching.CameraError);
        Assert.Same(original, RecordedImage(teaching));
        Assert.Equal(recipeBefore, JsonSerializer.Serialize(teaching.Recipes.Current));
        Assert.Equal(recipeBefore, JsonSerializer.Serialize(store.LoadRecipe(teaching.RecipeEditor.ActiveName)));
        Assert.Equal(imageBefore, store.LoadRecipeImage(teaching.RecipeEditor.ActiveName, original.Metadata.Number));
        await teaching.AddBoltPointCommand.ExecuteAsync(null);
        Assert.Contains("bolt image write failed", teaching.CameraError);
        Assert.Equal(recipeBefore, JsonSerializer.Serialize(teaching.Recipes.Current));
        Assert.Equal(recipeBefore, JsonSerializer.Serialize(store.LoadRecipe(teaching.RecipeEditor.ActiveName)));
        Assert.Same(original, Assert.Single(teaching.CarrierImages));
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt is not null);
        command.CommandText = "DROP TRIGGER FailBoltImage";
        command.ExecuteNonQuery();

        var cancelled = false;
        void CancelRecording()
        {
            cancelled = true;
            teaching.TeachCurrentPositionCommand.Cancel();
            teaching.AddBoltPointCommand.Cancel();
        }
        teaching.Inspection.LiveViewChanged += CancelRecording;
        try
        {
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
        }
        finally
        {
            teaching.Inspection.LiveViewChanged -= CancelRecording;
        }
        Assert.True(cancelled);
        Assert.Same(original, Assert.Single(teaching.CarrierImages));
        Assert.Equal(recipeBefore, JsonSerializer.Serialize(teaching.Recipes.Current));
        Assert.Equal(recipeBefore, JsonSerializer.Serialize(store.LoadRecipe(teaching.RecipeEditor.ActiveName)));
        Assert.Equal(imageBefore, store.LoadRecipeImage(teaching.RecipeEditor.ActiveName, original.Metadata.Number));
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Bolt is not null);
        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        Assert.Null(teaching.CameraError);
        Assert.Equal((0d, 0d), (teaching.SelectedPoint!.Position.Bolt!.X, teaching.SelectedPoint.Position.Bolt.Y));
        await teaching.RecipeEditor.LoadCommand.ExecuteAsync(teaching.RecipeEditor.ActiveName);
        await machine.ShutdownAsync();
    }

    [Fact]
    public async Task InspectionTeachingMovesToShuttleWithBothAxesTogether()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        settings.NgCarrierTransfer.ShuttlePlacePosition = new() { X = 35, Y = 60 };
        await using var services = CreateDisplayServices(out var feedback, settings);
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        try
        {
            var gantry = services.GetRequiredService<InspectionStation>();
            var pickupPosition = settings.NgCarrierTransfer.CarrierPickupPosition!;
            var shuttlePosition = settings.NgCarrierTransfer.ShuttlePlacePosition;
            await gantry.MoveToAsync(pickupPosition);
            var teaching = services.GetRequiredService<TeachingViewModel>();
            teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
            teaching.SelectedPoint = teaching.FilteredPoints.Single(
                point => point.Position.Target == TeachingTarget.NgShuttlePlace);
            await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);

            var axesMovedTogether = false;
            void ObserveShuttleMove(double x, double y, double z)
            {
                axesMovedTogether |= x > pickupPosition.X && x < shuttlePosition.X
                    && y > pickupPosition.Y && y < shuttlePosition.Y;
            }
            gantry.Motion.Feedback.PositionChanged += ObserveShuttleMove;
            try
            {
                await teaching.MoveToPointCommand.ExecuteAsync(null);
            }
            finally
            {
                gantry.Motion.Feedback.PositionChanged -= ObserveShuttleMove;
            }

            Assert.True(axesMovedTogether);
            Assert.Empty(feedback.AxisMoves);
            Assert.True(VirtualTestSupport.IsAt(gantry.Motion.Feedback, shuttlePosition));
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectionMoveToUsesRecordedXyWithoutRequiringInspectionImageOrRoi(bool barcode)
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.Inspection);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        try
        {
            var recipe = services.GetRequiredService<RecipeManager>().Current;
            VirtualTestSupport.TeachVirtualFiducials(recipe.BoltInspection.Fiducials1);
            var bolt = new BoltPoint { Id = VirtualTestSupport.BoltId(1), HeatSink = HeatSinkSlot.HeatSink1, X = 12, Y = 9 };
            recipe.Pcb.BoltPoints.Add(bolt);
            recipe.CarrierImages.AddRange([
                new() { Number = 1, BoltId = VirtualTestSupport.BoltId(1), Region = new(0, 0, 20, 20) },
                new() { Number = 2, IsBarcode = true, Center = new() { X = 25, Y = 16 }, Region = new(0, 0, 20, 20) },
                new() { Number = 3, IsBarcode = true, HeatSink = HeatSinkSlot.HeatSink2, Center = new(), Region = new(0, 0, 20, 20) },
            ]);
            var fov = recipe.CarrierImages.Single(item => item.IsBarcode == barcode && item.HeatSink == HeatSinkSlot.HeatSink1);
            var teaching = services.GetRequiredService<TeachingViewModel>();
            var gantry = services.GetRequiredService<InspectionStation>();
            teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point =>
                barcode ? point.Position.Target == TeachingTarget.DataMatrix : point.Position.Bolt == bolt);

            foreach (var region in new PixelRegion?[] { null, new(9999, 0, 20, 20) })
            {
                fov.Region = region;
                var recipeBefore = JsonSerializer.Serialize(recipe);
                await gantry.MoveToAsync(new() { X = 1, Y = 2 });
                await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
                Assert.Equal((recipe.GetInspectionPosition(fov).X, recipe.GetInspectionPosition(fov).Y), (teaching.SelectedPoint.Coordinates!.X, teaching.SelectedPoint.Coordinates!.Y));
                Assert.DoesNotContain("Not taught", teaching.SelectedPoint.PositionLabel);
                if (barcode)
                    Assert.False(gantry.HasBarcodeRegion(HeatSinkSlot.HeatSink1));

                await teaching.MoveToPointCommand.ExecuteAsync(null);

                Assert.True(VirtualTestSupport.IsAt(gantry.Motion.Feedback, recipe.GetInspectionPosition(fov)));
                Assert.Equal(recipeBefore, JsonSerializer.Serialize(recipe));
            }

            fov.Region = new(0, 0, 20, 20);
            if (barcode)
                Assert.True(gantry.HasBarcodeRegion(HeatSinkSlot.HeatSink1));

            await gantry.SetLiftUpAsync(false);
            Assert.False(teaching.IsMoveToPointAllowed);
            await Assert.ThrowsAsync<MotionInterlockException>(() => barcode
                ? teaching.Inspection.MoveToBarcodeAsync(HeatSinkSlot.HeatSink1)
                : teaching.Inspection.MoveToBoltAsync(bolt));
            await gantry.SetLiftUpAsync(true);

            recipe.CarrierImages.Remove(fov);
            if (barcode)
                Assert.False(gantry.HasBarcodeRegion(HeatSinkSlot.HeatSink1));
            if (barcode)
            {
                Assert.False(teaching.SelectedPoint.Position.HasPosition);
                Assert.False(teaching.IsMoveToPointAllowed);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    teaching.Inspection.MoveToBarcodeAsync(HeatSinkSlot.HeatSink1));
            }
            else
            {
                Assert.True(teaching.SelectedPoint.Position.HasPosition);
                Assert.Contains("No reference image", teaching.SelectedPoint.PositionLabel);
                Assert.True(teaching.IsMoveToPointAllowed);
                await gantry.MoveToAsync(new() { X = 1, Y = 2 });
                await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
                await teaching.MoveToPointCommand.ExecuteAsync(null);
                Assert.True(VirtualTestSupport.IsAt(gantry.Motion.Feedback, bolt.InspectionPosition!));

                bolt.X = null;
                Assert.False(teaching.SelectedPoint.Position.HasPosition);
                await Assert.ThrowsAsync<InvalidOperationException>(() => teaching.Inspection.MoveToBoltAsync(bolt));
            }
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task LoadedRecipeIsVisibleToExistingConsumers()
    {
        await using var services = CreateServices(FlowSettings());
        var recipes = services.GetRequiredService<RecipeManager>();
        _ = services.GetRequiredService<BoltFasteningStation>();
        var untaughtBolt = new BoltPoint { Head = FasteningHead.Pickup, X = 15, Y = 25 };
        Assert.Null(untaughtBolt.FasteningX);
        Assert.Null(untaughtBolt.FasteningY);
        var inspector = services.GetRequiredService<InspectionStation>();
        var editor = services.GetRequiredService<RecipeEditorViewModel>();
        var preview = new InspectionPreviewViewModel(recipes.Current);
        var frame = new ImageFrame(1, 1, 3, [160, 160, 160]);
        var region = new PixelRegion(0, 0, 1, 1);
        recipes.Current.BoltInspection.DataMatrix1.ThresholdMinimum = 128;
        preview.Clear(HeatSinkSlot.HeatSink1);
        preview.SetSavedImage(InspectionPreviewViewModel.CreateBitmap(frame), region);
        Assert.All(InspectionPreviewViewModel.CreateFrame(preview.Overlay!).Pixels, pixel => Assert.Equal(255, pixel));
        Assert.False(inspector.HasBarcodeRegion(HeatSinkSlot.HeatSink1));
        var saved = new Recipe
        {
            Name = "Other",
            BoltInspection = new() { DataMatrix1 = new() { ThresholdMinimum = 200 } },
            Pcb = new() { BoltPoints = [untaughtBolt] },
            CarrierImages = [new() { Number = 1, IsBarcode = true, Center = new(), Region = region }],
        };
        services.GetRequiredService<MachineStore>().SaveRecipe(saved);

        await recipes.LoadAsync(saved.Name);

        Assert.Equal("Other", editor.ActiveName);
        Assert.Equal("Other", editor.Name);
        Assert.Equal(200, preview.DataMatrixThresholdMinimum);
        await preview.InspectAsync(CancellationToken.None);
        Assert.False(preview.Success);
        Assert.True(inspector.HasBarcodeRegion(HeatSinkSlot.HeatSink1));
        Assert.Same(recipes.Current.CarrierImages[0], inspector.GetBarcodeFov(HeatSinkSlot.HeatSink1));
        var loadedBolt = Assert.Single(recipes.Current.Pcb.BoltPoints);
        Assert.Null(loadedBolt.FasteningX);
        Assert.Null(loadedBolt.FasteningY);
        loadedBolt.FasteningX = 17;
        loadedBolt.FasteningY = 25;
        await recipes.SaveAsync(saved.Name);
        await recipes.LoadAsync(saved.Name);
        loadedBolt = Assert.Single(recipes.Current.Pcb.BoltPoints);
        Assert.Equal((17d, 25d), (loadedBolt.FasteningX, loadedBolt.FasteningY));
    }

    [Fact]
    public async Task TeachingUnitSelectionOwnsHandoffAxesAndCancelsJog()
    {
        await using var services = CreateServices(FlowSettings());
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var supply = services.GetRequiredService<PcbSupplier>();
        var placement = services.GetRequiredService<PcbPlacer>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        await WaitUntilAsync(() => services.GetRequiredService<MachineState>().FeedbackReadiness.Homed);
        Assert.True(services.GetRequiredService<MachineState>().FeedbackReadiness.Homed,
            services.GetRequiredService<MachineState>().AlarmDetail);
        teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
        Assert.All(teaching.FilteredPoints, point => Assert.Equal(MotionGroup.PcbSupply, point.Position.MotionGroup));
        teaching.JogSpeed = 1;
        await WaitUntilAsync(() => teaching.IsJogXAllowed);
        var jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.XPlus);
        Assert.True(supply.Motion.Feedback.IsMoving);

        teaching.SelectedPoint = teaching.FilteredPoints.Single(
            point => point.Position.Target == TeachingTarget.SupplyHandoff);
        await jog.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(supply.Motion.Feedback.IsMoving);
        Assert.Equal(MotionGroup.PcbSupply, teaching.ActiveMotionGroup);
        Assert.Same(supply.Motion.Feedback, teaching.Motion.Feedback);
        Assert.Contains(OutputIo.PcbSupplyGripperClosed, TeachingRows(teaching).Keys);

        await WaitUntilAsync(() => teaching.IsJogXAllowed);
        jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.XPlus);
        Assert.True(supply.Motion.Feedback.IsMoving);
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        await jog.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(supply.Motion.Feedback.IsMoving);
        Assert.False(placement.Motion.Feedback.IsMoving);
        Assert.Equal(MotionGroup.PcbPlacementHandler, teaching.ActiveMotionGroup);
        Assert.All(teaching.FilteredPoints, point => Assert.Equal(MotionGroup.PcbPlacementHandler, point.Position.MotionGroup));
        teaching.SelectedPoint = teaching.FilteredPoints.Single(
            point => point.Position.Target == TeachingTarget.PlacementHandoff);
        Assert.Equal(HardwareArea.PcbPlacementHandler, teaching.SelectedTeachingUnit);
        Assert.Same(placement.Motion.Feedback, teaching.Motion.Feedback);
        Assert.DoesNotContain(OutputIo.Unused3, TeachingRows(teaching).Keys);
        Assert.DoesNotContain(OutputIo.PcbSupplyGripperClosed, TeachingRows(teaching).Keys);

        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        Assert.True(teaching.IsInspectionSelected);
        Assert.Equal(MotionGroup.InspectionGantry, teaching.ActiveMotionGroup);
        Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
    }

    [Fact]
    public async Task FasteningSafeZTeachingPersists()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.BoltFastening);
        settings.BoltFastening.SafeZ = 5;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var station = services.GetRequiredService<BoltFasteningStation>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        try
        {
            teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
            var point = teaching.FilteredPoints.Single(item => item.Position.Target == TeachingTarget.SafeZ);
            Assert.Equal(5, point.Coordinates!.Z);
            Assert.Equal(TeachingStorage.Machine, point.Storage);
            teaching.SelectedPoint = point;
            await station.MoveZAsync(9);
            await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.SaveError);
            var saved = services.GetRequiredService<MachineStore>().LoadSettings().Get<BoltFasteningSettings>();
            Assert.Equal(9, saved.SafeZ);
            Assert.Equal(9, point.Coordinates.Z);
            Assert.Equal(9, settings.BoltFastening.SafeZ);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task PlacementTeachingRecordsStandbyAndSavesReceiveZSeparately()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.PcbPlacement);
        settings.PcbPlacementHandler.ReceiveZ = null;
        await using var services = CreateMotionScopeServices(settings, out var probes);
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var placement = services.GetRequiredService<PcbPlacer>();
        await machine.InitializeAsync();
        var probe = probes[MotionGroup.PcbPlacementHandler];
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        Assert.DoesNotContain(teaching.FilteredPoints, point => point.Position.Target == TeachingTarget.SafeZ);
        var handoff = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.PlacementHandoff);
        teaching.SelectedPoint = handoff;
        await Assert.ThrowsAsync<MotionInterlockException>(() => placement.MoveAxisAsync(MotionAxis.Z, 7));
        await WaitUntilAsync(() => teaching.State.SetupEditingEnabled && teaching.Motion.Axes[MotionAxis.Z].State is not null);
        var originalZ = settings.PcbPlacementHandler.HandoffPosition.Z;
        try
        {
            Assert.False(teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Equal(originalZ, settings.PcbPlacementHandler.HandoffPosition.Z);

            // Standby XYZ requires all three axes; Receive Z only needs Z.
            Assert.True(await placement.HomeAxisAsync(MotionAxis.Z));
            Assert.False(placement.Motion.Feedback.GetAxisState(MotionAxis.X).Homed);
            await placement.MoveAxisAsync(MotionAxis.Z, 7);
            Assert.False(teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Equal(originalZ, handoff.Coordinates!.Z);

            var receive = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.PlacementReceiveZ);
            teaching.SelectedPoint = receive;
            Assert.False(receive.Position.HasPosition);
            await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Equal(7, settings.PcbPlacementHandler.ReceiveZ);
            Assert.Equal(7, services.GetRequiredService<MachineStore>().LoadSettings()
                .Get<PcbPlacementHandlerSettings>().ReceiveZ);
            Assert.Equal(originalZ, settings.PcbPlacementHandler.HandoffPosition.Z);
            teaching.SelectedPoint = handoff;

            await placement.MoveAxisAsync(MotionAxis.Z, settings.PcbPlacementHandler.HandoffPosition.Z);
            Assert.True(await placement.HomeHorizontalAsync());
            await placement.MoveAxisAsync(MotionAxis.Z, 7);
            await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Equal(7, handoff.Coordinates!.Z);
            Assert.Equal(7, settings.PcbPlacementHandler.HandoffPosition.Z);
            Assert.Equal(originalZ, services.GetRequiredService<MachineStore>().LoadSettings()
                .Get<PcbPlacementHandlerSettings>().HandoffPosition.Z);
            await teaching.SaveCommand.ExecuteAsync(null);
            Assert.Equal(7, settings.PcbPlacementHandler.HandoffPosition.Z);
            Assert.Equal(settings.PcbPlacementHandler.HandoffPosition.Z, placement.Motion.Feedback.Position.Z);
            Assert.Null(teaching.SaveError);

            await placement.MoveAxisAsync(MotionAxis.Z, 9);
            await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
            probe.OverrideState = (_, state) => state with { Homed = false };
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);

            Assert.Equal(7, handoff.Coordinates!.Z);
            Assert.Equal(7, settings.PcbPlacementHandler.HandoffPosition.Z);
            Assert.Equal(7, services.GetRequiredService<MachineStore>().LoadSettings()
                .Get<PcbPlacementHandlerSettings>().HandoffPosition.Z);
            Assert.Contains("Home", teaching.SaveError);
        }
        finally
        {
            probe.OverrideState = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task TeachingOutputsWaitForFeedbackAndCancelWithoutReversingPneumatics()
    {
        await using var services = CreateServices(FlowSettings());
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
        var io = services.GetRequiredService<VirtualIoService>();
        var state = services.GetRequiredService<MachineState>();
        var gripper = TeachingRows(teaching)[OutputIo.PcbSupplyGripperClosed];
        var signals = services.GetRequiredService<IoSignals>();
        var group = Assert.Single(teaching.TeachingIoGroups);
        Assert.All(group.Outputs, row => Assert.Same(signals.Outputs[row.Io.Signal], row.Io));
        Assert.All(group.Sensors, row => Assert.Same(signals.Inputs[row.Signal], row));
        Assert.All(group.Outputs.SelectMany(row => row.Io.Feedback),
            row => Assert.DoesNotContain(row, group.Sensors));
        await WaitUntilAsync(() => !gripper.IsToggleOutputAllowed);
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        var handler = services.GetRequiredService<PcbSupplier>();
        await WaitUntilAsync(() => state.FeedbackReadiness.Homed);
        var rotation = TeachingRows(teaching)[OutputIo.PcbSupplyRotate];
        var wasRotated = io.GetOutput(OutputIo.PcbSupplyRotate);
        await handler.MoveAxisAsync(MotionAxis.Z, 5);
        Assert.False(rotation.IsToggleOutputAllowed);
        Assert.Equal(OutputBlockReason.None, machine.ToggleDiagnosticOutput(OutputIo.PcbSupplyRotate));
        Assert.Equal(!wasRotated, io.GetOutput(OutputIo.PcbSupplyRotate));
        await WaitUntilAsync(() => handler.Rotation == (wasRotated
            ? PcbSupplyRotationState.Unrotated : PcbSupplyRotationState.Rotated));
        Assert.False(rotation.IsToggleOutputAllowed);
        Assert.Equal(OutputBlockReason.None, machine.ToggleDiagnosticOutput(OutputIo.PcbSupplyRotate));
        await WaitUntilAsync(() => handler.Rotation == (wasRotated
            ? PcbSupplyRotationState.Rotated : PcbSupplyRotationState.Unrotated));
        var handoff = services.GetRequiredService<PcbSupplySettings>().HandoffPosition;
        await handler.MoveToTeachingPositionAsync(
            new(TeachingTarget.SupplyHandoff, MotionGroup.PcbSupply, TeachMode.Full), handoff);
        await WaitUntilAsync(() => rotation.IsToggleOutputAllowed);
        await rotation.ToggleOutputCommand.ExecuteAsync(null);
        Assert.True(VirtualTestSupport.IsAt(handler.Motion.Feedback, handoff));
        Assert.Equal(wasRotated ? PcbSupplyRotationState.Unrotated : PcbSupplyRotationState.Rotated, handler.Rotation);
        await rotation.ToggleOutputCommand.ExecuteAsync(null);
        await handler.MoveAxisAsync(MotionAxis.X, handoff.X + 80);
        Assert.False(rotation.IsToggleOutputAllowed);
        await WaitUntilAsync(() => teaching.IsStepZPlusAllowed);
        await handler.MoveAxisAsync(MotionAxis.X, handoff.X);
        io.AutoResponseEnabled = false;
        await WaitUntilAsync(() => gripper.IsToggleOutputAllowed);

        var pending = gripper.ToggleOutputCommand.ExecuteAsync(null);
        Assert.True(io.GetOutput(gripper.Io.Signal));
        Assert.False(pending.IsCompleted);
        await WaitUntilAsync(() => !gripper.IsToggleOutputAllowed);
        Assert.True(state.IsRunning); // The feedback wait owns a machine operation.
        var feedback = io.GetOutputFeedback(gripper.Io.Signal)!;
        io.SetInput(feedback.OnInput, true);
        Assert.False(pending.IsCompleted); // Both inputs ON is not completion.
        io.SetInput(feedback.OffInput!.Value, false);
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => gripper.IsToggleOutputAllowed);

        var beforeSelection = handler.Motion.Feedback.Position;
        var releasing = gripper.ToggleOutputCommand.ExecuteAsync(null);
        Assert.False(releasing.IsCompleted);
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        await releasing.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(MotionGroup.PcbPlacementHandler, teaching.SelectedPoint!.Position.MotionGroup);
        Assert.Equal(beforeSelection, handler.Motion.Feedback.Position);
        Assert.False(io.GetOutput(gripper.Io.Signal));
        Assert.True(io.GetInput(feedback.OnInput));
        Assert.Equal(MachineAlarm.None, state.Alarm);
        await WaitUntilAsync(() => !gripper.IsToggleOutputAllowed);

        teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
        Assert.Same(gripper, TeachingRows(teaching)[OutputIo.PcbSupplyGripperClosed]);
        await WaitUntilAsync(() => gripper.IsToggleOutputAllowed);
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        var lift = TeachingRows(teaching)[OutputIo.PcbPlacementHandlerDown];
        var lowering = lift.ToggleOutputCommand.ExecuteAsync(null);
        await teaching.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await lowering;
        Assert.True(io.GetOutput(lift.Io.Signal));
        Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        Assert.Equal(MachineAlarm.None, state.Alarm);
    }

    [Fact]
    public async Task IpmSupportPreservesItsPositionDuringInitializationAndResetAndCanBeTaught()
    {
        await using var services = CreateServices(FlowSettings());
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PcbPlacementIpmSupport, true);
        await machine.InitializeAsync();
        try
        {
            Assert.True(io.GetOutput(OutputIo.PcbPlacementIpmSupport));
            var placer = services.GetRequiredService<PcbPlacer>();
            Assert.True(placer.IsIpmSupportEngaged);
            await Assert.ThrowsAsync<MotionInterlockException>(() => placer.SetLiftDownAsync(true));
            Assert.False(io.GetOutput(OutputIo.PcbPlacementHandlerDown));
            services.GetRequiredService<MachineState>().SetError(MachineAlarm.PcbPlacement, new InvalidOperationException("Reset with IPM supported"));
            await machine.ResetAsync();
            Assert.True(io.GetOutput(OutputIo.PcbPlacementIpmSupport));
            Assert.True(placer.IsIpmSupportEngaged);
            var teaching = services.GetRequiredService<TeachingViewModel>();
            teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
            Assert.Contains(teaching.TeachingIoGroups.SelectMany(group => group.Outputs),
                row => row.Io.Signal == OutputIo.PcbPlacementIpmSupport);
            Assert.DoesNotContain(teaching.TeachingIoGroups.SelectMany(group => group.Sensors),
                row => row.Signal is InputIo.PcbPlacementIpmSupportEngaged or InputIo.PcbPlacementIpmSupportRetracted);
            var support = services.GetRequiredService<IoSignals>().Outputs[OutputIo.PcbPlacementIpmSupport];
            await WaitUntilAsync(() => machine.IsSetTeachingOutputAllowed(support));
            await machine.SetTeachingOutputAsync(support, CancellationToken.None, CancellationToken.None);
            Assert.False(io.GetOutput(OutputIo.PcbPlacementIpmSupport));
            Assert.False(placer.IsIpmSupportEngaged);
            var output = new OutputSignalRow(support, machine);
            Assert.True(output.ToggleCommand.CanExecute(null));
            Assert.Equal(OutputBlockReason.None, machine.ToggleDiagnosticOutput(OutputIo.PcbPlacementIpmSupport));
            Assert.True(io.GetOutput(OutputIo.PcbPlacementIpmSupport));
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task TeachingPickupTableTogglesBothDirectionsAndWaitsForFeedback()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.BoltFastening);
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<VirtualIoService>();
        var station = services.GetRequiredService<BoltFasteningStation>();
        await machine.InitializeAsync();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        var table = Assert.Single(teaching.TeachingIoGroups.SelectMany(group => group.Outputs),
            row => row.Io.Signal == OutputIo.PickupTableDown);
        var position = station.Motion.Feedback.Position;
        try
        {
            await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PickupTableDown, false);
            await WaitUntilAsync(() => table.IsToggleOutputAllowed);
            await table.ToggleOutputCommand.ExecuteAsync(null);
            Assert.True(io.GetOutput(OutputIo.PickupTableDown));
            Assert.Equal(StationCylinderState.Down, station.PickupTablePosition);

            io.AutoResponseEnabled = false;
            await WaitUntilAsync(() => table.IsToggleOutputAllowed);
            var raising = table.ToggleOutputCommand.ExecuteAsync(null);
            Assert.False(io.GetOutput(OutputIo.PickupTableDown));
            Assert.False(raising.IsCompleted);
            Assert.True(state.IsRunning);
            io.SetInput(InputIo.PickupTableUp, true);
            Assert.False(raising.IsCompleted);
            io.SetInput(InputIo.PickupTableDown, false);
            await raising.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(StationCylinderState.Up, station.PickupTablePosition);

            await WaitUntilAsync(() => table.IsToggleOutputAllowed);
            var lowering = table.ToggleOutputCommand.ExecuteAsync(null);
            Assert.False(lowering.IsCompleted);
            teaching.JogStopCommand.Execute(null);
            await lowering.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(io.GetOutput(OutputIo.PickupTableDown));
            Assert.Equal(position, station.Motion.Feedback.Position);
            Assert.Equal(MachineAlarm.None, state.Alarm);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            await teaching.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task TeachingOutputsKeepOwnerMovementRulesAndReportFeedbackTimeout()
    {
        var settings = FlowSettings();
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        var state = services.GetRequiredService<MachineState>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        // HOME ends at the origin; this test explicitly prepares the horizontal travel height.
        await services.GetRequiredService<PcbPlacer>().MoveAxisAsync(
            MotionAxis.Z, services.GetRequiredService<PcbPlacementHandlerSettings>().HandoffPosition.Z);
        var teaching = services.GetRequiredService<TeachingViewModel>();
        Assert.True(state.Ready, state.AlarmDetail);
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        var lift = TeachingRows(teaching)[OutputIo.PcbPlacementHandlerDown];
        await lift.ToggleOutputCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => !teaching.IsStepXPlusAllowed);
        Assert.Contains(OutputIo.PcbPlacementIpmSupport, TeachingRows(teaching).Keys);
        await lift.ToggleOutputCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => teaching.IsStepXPlusAllowed);
        var ipm = TeachingRows(teaching)[OutputIo.PcbPlacementIpmDown];
        Assert.False(ipm.Io.HasFeedback);
        Assert.DoesNotContain(InputIo.PcbPlacementIpmDown, services.GetRequiredService<IoSignals>().Inputs.Keys);
        Assert.DoesNotContain(InputIo.PcbPlacementIpmUp, services.GetRequiredService<IoSignals>().Inputs.Keys);
        await ipm.ToggleOutputCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => teaching.IsStepXPlusAllowed);

        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        Assert.Contains(OutputIo.ShootBolt, TeachingRows(teaching).Keys);
        Assert.DoesNotContain(OutputIo.ShootingEscapeForward, TeachingRows(teaching).Keys);
        var directStart = teaching.TeachingIoGroups.SelectMany(group => group.Outputs)
            .Single(row => row.Io.Signal == OutputIo.PickupBoltStart);
        Assert.False(directStart.IsSupported);
        Assert.False(directStart.IsToggleOutputAllowed);
        await directStart.ToggleOutputCommand.ExecuteAsync(null);
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        foreach (var output in new[] { OutputIo.PickupHeadDown, OutputIo.ShootingHeadDown })
        {
            var head = TeachingRows(teaching)[output];
            await head.ToggleOutputCommand.ExecuteAsync(null);
            Assert.True(io.GetOutput(output));
            Assert.False(services.GetRequiredService<BoltFasteningStation>().IsHorizontalMoveAllowed);
            await WaitUntilAsync(() => teaching.IsStepXPlusAllowed);
            await head.ToggleOutputCommand.ExecuteAsync(null);
            Assert.False(io.GetOutput(output));
            Assert.True(services.GetRequiredService<BoltFasteningStation>().IsHorizontalMoveAllowed);
        }

        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        var ngGripper = TeachingRows(teaching)[OutputIo.NgCarrierGripperClose];
        await ngGripper.ToggleOutputCommand.ExecuteAsync(null);
        Assert.True(io.GetOutput(ngGripper.Io.Signal));
        Assert.True(io.GetInput(InputIo.NgCarrierGripperClosed));
        await ngGripper.ToggleOutputCommand.ExecuteAsync(null);
        Assert.False(io.GetOutput(ngGripper.Io.Signal));
        Assert.True(io.GetInput(InputIo.NgCarrierGripperOpen));

        var ngLift = TeachingRows(teaching)[OutputIo.NgCarrierPickupDown];
        settings.Units.Inspection = false;
        await WaitUntilAsync(() => ngLift.IsToggleOutputAllowed);
        settings.Units.Inspection = true;
        io.AutoResponseEnabled = false;
        var pending = ngLift.ToggleOutputCommand.ExecuteAsync(null);
        teaching.JogStopCommand.Execute(null);
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(MachineAlarm.None, state.Alarm);
        Assert.True(io.GetOutput(ngLift.Io.Signal));

        settings.Options.TimeoutMilliseconds = 50;
        io.SetOutput(ngLift.Io.Signal, false); // External output change; toggle must read the current DO.
        await ngLift.ToggleOutputCommand.ExecuteAsync(null);
        Assert.Equal(MachineAlarm.NgCarrierTransfer, state.Alarm);
    }

    [Fact]
    public async Task TeachingReportsMotionAndHomeBlocks()
    {
        var settings = FlowSettings();
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        await machine.InitializeAsync();
        await WaitUntilAsync(() => teaching.MotionHint == TeachingMotionHint.HomeRequired);
        Assert.False(teaching.IsJogXAllowed);
        Assert.True(teaching.IsHomeAllowed);

        io.SetInput(InputIo.Door1Open, false);
        Assert.True(services.GetRequiredService<MachineState>().DoorInterlockReady);
        Assert.Equal(HomeBlockReason.None, teaching.HomeBlock);
        Assert.True(teaching.IsHomeAllowed);
        io.SetInput(InputIo.Door1Open, true);
        Assert.Equal(HomeBlockReason.None, teaching.HomeBlock);

        var motion = services.GetRequiredKeyedService<IXyMotion>(MotionGroup.PcbPlacementHandler);
        motion.SetServo(MotionAxis.Z, false);
        await WaitUntilAsync(() => teaching.MotionHint == TeachingMotionHint.ServoOff);
        Assert.False(teaching.IsHomeAllowed);

        settings.Units.PcbPlacement = false;
        Assert.Equal(HomeBlockReason.UnitDisabled, teaching.HomeBlock);
        Assert.Equal(TeachingMotionHint.UnitDisabled, teaching.MotionHint);
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        Assert.Equal(HomeBlockReason.None, teaching.HomeBlock);
        Assert.Equal(TeachingMotionHint.HomeRequired, teaching.MotionHint);
        Assert.True(teaching.IsHomeAllowed);
    }

    [Fact]
    public async Task TeachingControlsOnlyItsOwnStopper()
    {
        await using var services = CreateServices(FlowSettings());
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        await machine.InitializeAsync();
        (HardwareArea Unit, OutputIo Output, InputIo Down, InputIo Up)[] stoppers = [
            (HardwareArea.PcbPlacementHandler, OutputIo.PcbPlacementStopperUp,
                InputIo.PcbPlacementStopperDown, InputIo.PcbPlacementStopperUp),
            (HardwareArea.BoltFastening, OutputIo.BoltFasteningStopperUp,
                InputIo.BoltFasteningStopperDown, InputIo.BoltFasteningStopperUp),
            (HardwareArea.InspectionGantry, OutputIo.InspectionStopperUp,
                InputIo.InspectionStopperDown, InputIo.InspectionStopperUp),
        ];
        var changed = new ConcurrentQueue<OutputIo>();
        io.OutputChanged += (signal, _) => changed.Enqueue(signal);

        foreach (var (unit, output, down, up) in stoppers)
        {
            teaching.SelectedTeachingUnit = unit;
            var stopper = TeachingRows(teaching)[output];
            Assert.Contains(teaching.TeachingIoGroups.SelectMany(group => group.Outputs),
                row => row == stopper);
            await WaitUntilAsync(() => stopper.IsToggleOutputAllowed);
            await stopper.ToggleOutputCommand.ExecuteAsync(null);
            Assert.False(io.GetInput(down));
            Assert.True(io.GetInput(up));
            await stopper.ToggleOutputCommand.ExecuteAsync(null);
            Assert.True(io.GetInput(down));
            Assert.False(io.GetInput(up));
            Assert.All(changed, signal => Assert.Equal(output, signal));
            changed.Clear();
        }
    }

    [Fact]
    public async Task TeachingAllowsMovementAndHomeWithBothHandlersAtHandoff()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.PcbSupply);
        settings.Units.PcbPlacement = true;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var supply = services.GetRequiredService<PcbSupplier>();
        var placement = services.GetRequiredService<PcbPlacer>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        try
        {
            io.SetInput(InputIo.PcbSupplyPcbDetected, true);
            Assert.True(machine.IsHomeAllowed);
            await machine.HomeAsync(CancellationToken.None);
            await supply.PrepareHandoffAsync(CancellationToken.None);
            await placement.MoveToTeachingPositionAsync(
                new(TeachingTarget.PlacementHandoff, MotionGroup.PcbPlacementHandler, TeachMode.Full),
                settings.PcbPlacementHandler.HandoffPosition);
            Assert.True(VirtualTestSupport.IsAt(supply.Motion.Feedback, settings.PcbSupply.HandoffPosition));
            Assert.True(VirtualTestSupport.IsAt(placement.Motion.Feedback, settings.PcbPlacementHandler.HandoffPosition));

            foreach (var group in new[] { HardwareArea.PcbSupply, HardwareArea.PcbPlacementHandler })
            {
                teaching.SelectedTeachingUnit = group;
                await WaitUntilAsync(() => teaching.IsStepXPlusAllowed);
                var feedback = group == HardwareArea.PcbSupply ? supply.Motion.Feedback : placement.Motion.Feedback;
                var expectedX = feedback.Position.X + teaching.StepDistance;

                await teaching.StepCommand.ExecuteAsync(TeachingDirection.XPlus);

                Assert.Equal(expectedX, feedback.Position.X, 6);
                Assert.Equal(MachineAlarm.None, state.Alarm);
            }

            var supplyPosition = supply.Motion.Feedback.Position;
            var manual = services.GetRequiredService<MotionDiagnosticsViewModel>();
            var placementX = manual.Axes.Single(
                row => row.Group == MotionGroup.PcbPlacementHandler && row.Axis == MotionAxis.X);
            await WaitUntilAsync(() => placementX.IsHomeAllowed);
            await placementX.HomeCommand.ExecuteAsync(null);
            Assert.Equal(0, placement.Motion.Feedback.Position.X);

            await WaitUntilAsync(() => teaching.IsHomeAllowed);
            await teaching.HomeCommand.ExecuteAsync(null);
            Assert.Equal((0, 0, 0), placement.Motion.Feedback.Position);
            Assert.All(placement.Motion.Feedback.Axes, axis => Assert.True(placement.Motion.Feedback.GetAxisState(axis).Homed));
            Assert.Equal(supplyPosition, supply.Motion.Feedback.Position);
            Assert.Equal(MachineAlarm.None, state.Alarm);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task TeachingControlsOnlyItsOwnBackupPlate()
    {
        var settings = FlowSettings();
        settings.Units.Inspection = false;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        (HardwareArea Group, TeachingTarget Target, InputIo Up, InputIo Down, OutputIo Output)[] stations = [
            (
                HardwareArea.PcbPlacementHandler,
                TeachingTarget.HeatSink1PcbPlacement,
                InputIo.PcbPlacementBackupPlateUp,
                InputIo.PcbPlacementBackupPlateDown,
                OutputIo.PcbPlacementBackupPlateUp),
            (
                HardwareArea.InspectionGantry,
                TeachingTarget.InspectionWaiting,
                InputIo.InspectionBackupPlateUp,
                InputIo.InspectionBackupPlateDown,
                OutputIo.InspectionBackupPlateUp),
        ];
        foreach (var station in stations)
        {
            await ((IIoService)io).SetOutputAndWaitAsync(station.Output, false);
        }

        foreach (var (group, target, up, down, output) in stations)
        {
            teaching.SelectedTeachingUnit = group;
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == target);
            var plate = TeachingRows(teaching)[output];
            await WaitUntilAsync(() => plate.IsToggleOutputAllowed);
            await plate.ToggleOutputCommand.ExecuteAsync(null);
            Assert.True(io.GetInput(up));
            Assert.False(io.GetInput(down));
            foreach (var other in stations.Where(station => station.Group != group))
            {
                Assert.False(TeachingRows(teaching).ContainsKey(other.Output));
                Assert.False(io.GetInput(other.Up));
            }

            await plate.ToggleOutputCommand.ExecuteAsync(null);
            Assert.False(io.GetInput(up));
            Assert.True(io.GetInput(down));
        }

        var state = services.GetRequiredService<MachineState>();
        Assert.True(machine.IsHomeAllowed);
        await machine.HomeAsync(CancellationToken.None);
        var supply = services.GetRequiredKeyedService<IXyMotion>(MotionGroup.PcbSupply);
        await supply.MoveAxisAsync(MotionAxis.X, settings.PcbSupply.HandoffPosition.X, 1_000);
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        Assert.Equal(settings.PcbSupply.HandoffPosition.X, supply.Position.X);
        await WaitUntilAsync(() => teaching.IsJogXAllowed);
        var placementPlate = TeachingRows(teaching)[OutputIo.PcbPlacementBackupPlateUp];
        await WaitUntilAsync(() => placementPlate.IsToggleOutputAllowed);
        await placementPlate.ToggleOutputCommand.ExecuteAsync(null);
        await placementPlate.ToggleOutputCommand.ExecuteAsync(null);
        supply.SetServo(MotionAxis.X, false);
        Assert.False(machine.IsManualMotionReady(MotionGroup.PcbSupply));
        await WaitUntilAsync(() => placementPlate.IsToggleOutputAllowed);
        io.SetInput(InputIo.AutoMode, false);
        Assert.True(state.AutoMode);
        Assert.True(placementPlate.IsToggleOutputAllowed);
        io.SetInput(InputIo.AutoMode, true);

        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        settings.Options.TimeoutMilliseconds = 50;
        io.AutoResponseEnabled = false;
        await TeachingRows(teaching)[OutputIo.InspectionBackupPlateUp].ToggleOutputCommand.ExecuteAsync(null);
        Assert.Equal(MachineAlarm.MainConveyor, state.Alarm);
    }

    [Fact]
    public async Task TeachingSavePersistsHandoffAndRecipeUnderIdleManualControl()
    {
        var settings = FlowSettings();
        var store = VirtualTestSupport.OpenMachineStore(
            Path.Combine(Path.GetTempPath(), $"IBTM-buffer-teaching-{Guid.NewGuid():N}.db"));
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings)
            .BuildServiceProvider();
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        await WaitUntilAsync(() => teaching.IsSaveAllowed);
        var supplyMotion = services.GetRequiredKeyedService<IXyMotion>(MotionGroup.PcbSupply);
        await supplyMotion.MoveToXYAsync(70, 20, settings.PcbSupply.Motion.HorizontalSpeed);
        await supplyMotion.MoveAxisAsync(MotionAxis.Z, 4, settings.PcbSupply.Motion.ZSpeed);
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.SupplyHandoff);
        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        Assert.Equal((70, 20, 4), (settings.PcbSupply.HandoffPosition.X,
            settings.PcbSupply.HandoffPosition.Y, settings.PcbSupply.HandoffPosition.Z));
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        var placementMotion = services.GetRequiredKeyedService<IXyMotion>(MotionGroup.PcbPlacementHandler);
        await placementMotion.MoveToXYAsync(75, 25, settings.PcbPlacementHandler.Motion.HorizontalSpeed);
        await placementMotion.MoveAxisAsync(MotionAxis.Z, 7, settings.PcbPlacementHandler.Motion.ZSpeed);
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.PlacementHandoff);
        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        teaching.RecipeEditor.Name = "Unsaved product name";
        // Leaving and reopening Teaching must not replace recorded coordinates or the edited recipe name.
        await teaching.ShutdownAsync();
        teaching.Activate();
        teaching.Deactivate(); // This test verifies data without a WPF display dispatcher.
        Assert.Equal("Unsaved product name", teaching.RecipeEditor.Name);
        Assert.Equal((75, 25, 7), (
            teaching.SelectedPoint!.Coordinates!.X, teaching.SelectedPoint.Coordinates!.Y, teaching.SelectedPoint.Coordinates!.Z));
        teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
        var recordedHandoff = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.SupplyHandoff);
        Assert.Equal((70, 20, 4), (recordedHandoff.Coordinates!.X, recordedHandoff.Coordinates!.Y, recordedHandoff.Coordinates!.Z));
        var recipe = services.GetRequiredService<RecipeManager>().Current;
        recipe.BoltInspection.LightLevel = 123;
        teaching.RecipeEditor.Name = " ";
        Assert.False(teaching.IsSaveAllowed);
        await teaching.SaveCommand.ExecuteAsync(null);
        Assert.Equal(70, settings.PcbSupply.HandoffPosition.X);
        Assert.Empty(store.RecipeNames);
        teaching.RecipeEditor.Name = "Unified teaching";

        teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
        Assert.Equal(70, teaching.FilteredPoints.Single(
            point => point.Position.Target == TeachingTarget.SupplyHandoff).Coordinates!.X);
        teaching.SelectedTeachingUnit = HardwareArea.PcbPlacementHandler;
        Assert.Equal(75, teaching.FilteredPoints.Single(
            point => point.Position.Target == TeachingTarget.PlacementHandoff).Coordinates!.X);
        Assert.Equal(70, settings.PcbSupply.HandoffPosition.X);
        recipe.PcbSupply.Pcb1PickPosition = new() { X = 12, Y = 34, Z = 56 };

        using (services.GetRequiredService<OperationCancellation>().Link())
        {
            await WaitUntilAsync(() => !teaching.IsSaveAllowed);
            await teaching.SaveCommand.ExecuteAsync(null);
            Assert.Equal(70, settings.PcbSupply.HandoffPosition.X);
        }

        await WaitUntilAsync(() => teaching.IsSaveAllowed);

        io.SetInput(InputIo.AutoMode, false);
        await WaitUntilAsync(() => !teaching.IsSaveAllowed);
        await teaching.SaveCommand.ExecuteAsync(null);
        Assert.Equal(70, settings.PcbSupply.HandoffPosition.X);

        io.SetInput(InputIo.AutoMode, true);
        await WaitUntilAsync(() => teaching.IsSaveAllowed);
        settings.Units.PcbSupply = false;
        await teaching.SaveCommand.ExecuteAsync(null);

        Assert.Null(teaching.SaveError);
        Assert.Equal(70, settings.PcbSupply.HandoffPosition.X);
        Assert.Equal(75, settings.PcbPlacementHandler.HandoffPosition.X);
        var saved = store.LoadSettings().Get<PcbSupplySettings>();
        var savedPlacement = store.LoadSettings().Get<PcbPlacementHandlerSettings>();
        Assert.Equal(70, saved.HandoffPosition.X);
        Assert.Equal(20, saved.HandoffPosition.Y);
        Assert.Equal(4, saved.HandoffPosition.Z);
        Assert.Equal(75, savedPlacement.HandoffPosition.X);
        Assert.Equal(25, savedPlacement.HandoffPosition.Y);
        Assert.Equal(7, savedPlacement.HandoffPosition.Z);
        var savedRecipe = store.LoadRecipe("Unified teaching");
        Assert.Equal(34, savedRecipe.PcbSupply.Pcb1PickPosition.Y);
        Assert.Equal(123, savedRecipe.BoltInspection.LightLevel);
        Assert.Equal("Unified teaching", teaching.RecipeEditor.ActiveName);
        Assert.Contains("Unified teaching", teaching.RecipeEditor.Recipes);

        await teaching.ShutdownAsync();
        teaching.Activate();
        teaching.Deactivate();
        Assert.Equal((75, 25, 7), (
            teaching.SelectedPoint!.Coordinates!.X, teaching.SelectedPoint.Coordinates!.Y, teaching.SelectedPoint.Coordinates!.Z));

        teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
        teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.SupplyHandoff)
            .Teach(80, 0, 0);
        teaching.SaveError = "Previous save failure";
        void StopBeforeWriting(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(TeachingViewModel.SaveError) && teaching.SaveError is null)
                machine.Stop();
        }

        teaching.PropertyChanged += StopBeforeWriting;
        try
        {
            await teaching.SaveCommand.ExecuteAsync(null);
        }
        finally
        {
            teaching.PropertyChanged -= StopBeforeWriting;
        }

        Assert.Equal(80, settings.PcbSupply.HandoffPosition.X);
        Assert.Equal(70, store.LoadSettings().Get<PcbSupplySettings>().HandoffPosition.X);
        Assert.Contains("cancelled", teaching.SaveError);
        await WaitUntilAsync(() => teaching.IsSaveAllowed);
        await teaching.SaveCommand.ExecuteAsync(null);
        Assert.Null(teaching.SaveError);
        Assert.Equal(80, store.LoadSettings().Get<PcbSupplySettings>().HandoffPosition.X);

        // A failed recipe write must report the partial save and remain retryable.
        using var connection = new SqliteConnection($"Data Source={store.DatabaseFile}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER FailTeachingRecipe BEFORE INSERT ON Recipes BEGIN SELECT RAISE(ABORT, 'recipe write failed'); END";
        command.ExecuteNonQuery();
        teaching.RecipeEditor.Name = "Teaching retry";
        teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.SupplyHandoff)
            .Teach(90, 0, 0);
        await teaching.SaveCommand.ExecuteAsync(null);
        Assert.Contains("recipe was not saved", teaching.SaveError);
        Assert.Contains("recipe write failed", teaching.SaveError);
        Assert.Equal(90, store.LoadSettings().Get<PcbSupplySettings>().HandoffPosition.X);
        Assert.DoesNotContain("Teaching retry", store.RecipeNames);
        Assert.Equal("Unified teaching", teaching.RecipeEditor.ActiveName);

        command.CommandText = "DROP TRIGGER FailTeachingRecipe";
        command.ExecuteNonQuery();
        await teaching.SaveCommand.ExecuteAsync(null);
        Assert.Null(teaching.SaveError);
        Assert.Null(teaching.RecipeEditor.Error);
        Assert.Equal("Teaching retry", teaching.RecipeEditor.ActiveName);
        Assert.Equal(123, store.LoadRecipe("Teaching retry").BoltInspection.LightLevel);
    }

    [Fact]
    public async Task TeachingSaveRetriesFailedBoltPositionRecordingWithoutReplacingCoordinates()
    {
        var settings = FlowSettings();
        settings.Units = EnableOnly(MachineUnit.BoltFastening);
        settings.BoltFastening.SafeZ = 5;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var store = services.GetRequiredService<MachineStore>();
        var motion = services.GetRequiredKeyedService<IXyMotion>(MotionGroup.BoltFastening);
        await store.SaveSettingsAsync(settings.Sections);
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.SafeZ);
        await motion.MoveAxisAsync(MotionAxis.Z, 8, 10_000);
        await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
        using var connection = new SqliteConnection($"Data Source={store.DatabaseFile}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER FailBoltTeaching BEFORE UPDATE ON Settings WHEN NEW.Key = 'BoltFasteningSettings' BEGIN SELECT RAISE(ABORT, 'bolt teaching write failed'); END";
        command.ExecuteNonQuery();

        await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);

        Assert.Contains("bolt teaching write failed", teaching.SaveError);
        Assert.Equal(8, settings.BoltFastening.SafeZ);
        Assert.Equal(5, store.LoadSettings().Get<BoltFasteningSettings>().SafeZ);
        command.CommandText = "DROP TRIGGER FailBoltTeaching";
        command.ExecuteNonQuery();
        // Saving retries the recorded value, even after the physical axis has moved elsewhere.
        await motion.MoveAxisAsync(MotionAxis.Z, 12, 10_000);
        await WaitUntilAsync(() => teaching.IsSaveAllowed);
        await teaching.SaveCommand.ExecuteAsync(null);

        Assert.Null(teaching.SaveError);
        Assert.Equal(8, settings.BoltFastening.SafeZ);
        Assert.Equal(8, store.LoadSettings().Get<BoltFasteningSettings>().SafeZ);
        Assert.Equal(12, motion.Position.Z);
        teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
        Assert.Equal(8, teaching.SelectedPoint!.Coordinates!.Z);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeachingSaveCancelledBeforeExecutionKeepsRecordedCoordinates(bool closeTeaching)
    {
        var settings = FlowSettings();
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
        var operations = services.GetRequiredService<OperationCancellation>();
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        await WaitUntilAsync(() => teaching.IsSaveAllowed);
        teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.SupplyHandoff)
            .Teach(70, 0, 0);

        void CancelWhenStarted()
        {
            if (!operations.HasActiveOperations)
                return;
            if (closeTeaching)
                teaching.Deactivate();
            else
                machine.Stop();
        }

        operations.ActivityChanged += CancelWhenStarted;
        await teaching.SaveCommand.ExecuteAsync(null);
        operations.ActivityChanged -= CancelWhenStarted;

        Assert.Equal(70, settings.PcbSupply.HandoffPosition.X);
        Assert.Null(teaching.SaveError);
        Assert.False(operations.HasActiveOperations);
    }

    [Fact]
    public async Task FasteningTeachingAdjustsOneAxisWithHeadsDownAndPreservesPositioningRules()
    {
        var settings = FlowSettings();
        settings.Units.Inspection = false;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<VirtualIoService>();
        var gantry = services.GetRequiredService<BoltFasteningStation>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        await machine.InitializeAsync();
        await gantry.RaiseCylindersAsync();
        Assert.True(await gantry.HomeAxisAsync(MotionAxis.Z));
        Assert.True(await gantry.HomeHorizontalAsync());
        await gantry.MoveToXYAsync(20, 20);
        await gantry.MoveZAsync(10);
        await Task.WhenAll(
            ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PickupHeadDown, true),
            ((IIoService)io).SetOutputAndWaitAsync(OutputIo.ShootingHeadDown, true));
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        teaching.SelectedPoint = teaching.FilteredPoints.Single(
            point => point.Position.Target == TeachingTarget.BoltPickup);
        teaching.JogSpeed = 1;
        teaching.StepDistance = 0.1;
        await WaitUntilAsync(() => !teaching.IsMoveToPointAllowed);
        await WaitUntilAsync(() => teaching.IsTeachCurrentPositionAllowed);
        Assert.Equal(HomeBlockReason.FasteningNotRaised, machine.GetHomeBlock(requireRaised: true));
        await WaitUntilAsync(() => teaching.IsStepXPlusAllowed);

        await teaching.StepCommand.ExecuteAsync(TeachingDirection.XPlus);
        await WaitUntilAsync(() => teaching.IsStepYMinusAllowed);
        await teaching.StepCommand.ExecuteAsync(TeachingDirection.YMinus);
        var adjusted = gantry.Motion.Feedback.Position;
        Assert.Equal(20.1, adjusted.X, 6);
        Assert.Equal(19.9, adjusted.Y, 6);
        Assert.Equal(10, adjusted.Z);
        await WaitUntilAsync(() => teaching.IsJogXAllowed);
        var jog = teaching.JogCommand.ExecuteAsync(TeachingDirection.XPlus);
        await WaitUntilAsync(() => gantry.Motion.Feedback.Position.X > 20.1);
        Assert.Equal(MotionCommand.Adjustment, gantry.Motion.Feedback.Command);
        teaching.JogStopCommand.Execute(null);
        await jog.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(MotionCommand.None, gantry.Motion.Feedback.Command);
        var stopped = gantry.Motion.Feedback.Position;
        await Task.Delay(30);
        Assert.Equal(stopped, gantry.Motion.Feedback.Position);
        Assert.Equal(adjusted.Y, stopped.Y);
        Assert.Equal(10, stopped.Z);
        Assert.True(io.GetInput(InputIo.PickupHeadDown));
        Assert.True(io.GetInput(InputIo.ShootingHeadDown));
        await WaitUntilAsync(() => !state.IsRunning);
        Assert.Equal(MachineAlarm.None, state.Alarm);
        await Assert.ThrowsAsync<MotionInterlockException>(() => gantry.MoveToXYAsync(30, 30));
        await Assert.ThrowsAsync<MotionInterlockException>(() => gantry.HomeHorizontalAsync());

        await gantry.AdjustAxisAsync(MotionAxis.X, -56.561, 10_000);
        Assert.Equal(-56.561, gantry.Motion.Feedback.Position.X, 6);
        Assert.Equal(MotionCommand.None, gantry.Motion.Feedback.Command);
        await gantry.AdjustAxisAsync(MotionAxis.X, 201, 10_000);
        using var jogStop = new CancellationTokenSource();
        var motion = services.GetRequiredKeyedService<IXyMotion>(MotionGroup.BoltFastening);
        var beyondOldMaximum = motion.JogAsync(MotionAxis.X, 10, jogStop.Token);
        await WaitUntilAsync(() => gantry.Motion.Feedback.Position.X > 201.1);
        jogStop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => beyondOldMaximum);
        Assert.Equal(stopped.Y, gantry.Motion.Feedback.Position.Y);
        Assert.Equal(stopped.Z, gantry.Motion.Feedback.Position.Z);
        await WaitUntilAsync(() => teaching.IsStepXPlusAllowed);

        await gantry.RaiseCylindersAsync();
        await WaitUntilAsync(() => teaching.IsMoveToPointAllowed);
        var positioning = MotionCommand.None;
        gantry.Motion.Feedback.MovingChanged += moving =>
        {
            if (moving)
                positioning = gantry.Motion.Feedback.Command;
        };
        await gantry.MoveToXYAsync(200, stopped.Y);
        Assert.Equal(MotionCommand.Positioning, positioning);
        Assert.Equal(MotionCommand.None, gantry.Motion.Feedback.Command);

        await WaitUntilAsync(() => teaching.IsJogXAllowed);
        var fail = true;
        gantry.Motion.Feedback.PositionChanged += (_, _, _) =>
        {
            if (!fail)
                return;
            fail = false;
            throw new MotionException("Injected teaching move", new IOException());
        };
        await teaching.JogCommand.ExecuteAsync(TeachingDirection.XMinus);
        Assert.Equal(MachineAlarm.MotionUnavailable, state.Alarm);
        Assert.False(gantry.Motion.Feedback.IsMoving);
        Assert.Equal(MotionCommand.None, gantry.Motion.Feedback.Command);
    }

    public enum TeachingStopAction
    {
        Stop,
        ChangeUnit,
        Close,
    }
    [Fact]
    public async Task InspectionStepUsesSelectedManualSpeed()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        services.GetRequiredService<UnitSettings>().Inspection = true;
        var machine = services.GetRequiredService<MachineController>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var motion = services.GetRequiredKeyedService<IXyMotion>(MotionGroup.InspectionGantry);
        var settings = services.GetRequiredService<InspectionGantrySettings>();
        await machine.InitializeAsync();
        try
        {
            await motion.HomeHorizontalAsync(1_000);
            teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
            teaching.JogSpeed = 10;
            settings.Motion.HorizontalSpeed = 0;
            var before = motion.Position;

            await teaching.StepCommand.ExecuteAsync(TeachingDirection.XPlus);

            Assert.Null(teaching.SaveError);
            Assert.Equal(before.X + teaching.StepDistance, motion.Position.X, 3);
            await WaitUntilAsync(() => teaching.IsStepXPlusAllowed);

            settings.Motion.HorizontalSpeed = 100;
            teaching.JogSpeed = 0;
            before = motion.Position;
            await teaching.StepCommand.ExecuteAsync(TeachingDirection.XPlus);

            Assert.NotNull(teaching.SaveError);
            Assert.Equal(before, motion.Position);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }
}
