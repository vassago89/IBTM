using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using IBTM.BoltFastening;
using IBTM.Core;
using IBTM.Device;
using IBTM.Inspection;
using IBTM.PcbPlacement;
using IBTM.Storage;
using IBTM.UI;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IBTM.Virtual.Tests;

public sealed class PcbHistoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FiducialFailurePolicySurvivesReloadAndDoesNotExcludeHeightNg(bool excludeFromNg)
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var store = services.GetRequiredService<MachineStore>();
        var settings = services.GetRequiredService<MachineSettings>();
        settings.PcbHistory.Directory = store.DatabaseFile + ".results";
        settings.InspectionGantry.ExcludeFiducialFromNg = excludeFromNg;
        store.SaveSettings([settings.InspectionGantry]);
        Assert.Equal(excludeFromNg, store.LoadSettings().Get<InspectionGantrySettings>().ExcludeFiducialFromNg);
        var assembly = services.GetRequiredService<InspectionStation>().Station.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.RecordAlignment(new(DateTimeOffset.Now, new(new(0, 0), new(1, 2), 0), new(new(10, 0), new(11, 2), 0)));
        assembly.RecordFiducialFailure("Fiducial 2: not found", excludeFromNg);
        assembly.CompleteInspection();
        await history.FlushAsync();

        settings.InspectionGantry.ExcludeFiducialFromNg = !excludeFromNg;
        var reopened = new MachineStore(store.DatabaseFile);
        var record = Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory));
        var loaded = reopened.LoadPcb(record);
        Assert.Null(loaded.Alignment);
        Assert.Equal("Fiducial 2: not found", loaded.FiducialError);
        Assert.Equal(excludeFromNg, loaded.IsFiducialNgExcluded);
        Assert.Equal(excludeFromNg ? AssemblyResult.Ok : AssemblyResult.Ng, loaded.Result);

        assembly.RecordHeight(VirtualTestSupport.BoltId(1), new(DateTimeOffset.Now, new(3, 4, 10), 0, 1, 2));
        assembly.CompleteInspection();
        await history.FlushAsync();
        Assert.Equal(AssemblyResult.Ng, Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory)).Result);
        assembly.ClearInspectionResults();
        await history.FlushAsync();
        var cleared = Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory));
        Assert.Null(cleared.FiducialError);
        Assert.False(cleared.IsFiducialNgExcluded);
        Assert.Equal(AssemblyResult.Pending, cleared.Result);

        var newAlignment = new PcbAlignment(DateTimeOffset.Now,
            new(new(0, 0), new(3, 4), 0), new(new(10, 0), new(13, 4), 0));
        assembly.RecordAlignment(newAlignment);
        assembly.CompleteInspection();
        await history.FlushAsync();
        var reinspected = reopened.LoadPcb(Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory)));
        Assert.Null(reinspected.FiducialError);
        Assert.False(reinspected.IsFiducialNgExcluded);
        Assert.Equal(newAlignment, reinspected.Alignment);
        Assert.Equal(AssemblyResult.Ok, reinspected.Result);
        Assert.Equal("Fiducial 2: not found", loaded.FiducialError);
        Assert.Equal(excludeFromNg, loaded.IsFiducialNgExcluded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReinspectionKeepsFasteningNgAndShowsOnlyCurrentPhotos(bool failImageDelete)
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var store = services.GetRequiredService<MachineStore>();
        var directory = store.DatabaseFile + ".results";
        services.GetRequiredService<MachineSettings>().PcbHistory.Directory = directory;
        var station = services.GetRequiredService<InspectionStation>().Station;
        var pcb = station.GetAssembly(HeatSinkSlot.HeatSink1);
        var other = station.GetAssembly(HeatSinkSlot.HeatSink2);
        var bolt = VirtualTestSupport.BoltId(1);
        var curve = new AdcTorqueCurve(1, 30, [1, 2], 60, 2, 2, 1, 0);
        pcb.IsPlacementCompleted = true;
        pcb.RecordBolt(FasteningHead.Pickup, bolt, new(false, 2) { TorqueCurve = curve });
        pcb.CompleteFastening();
        pcb.PcbBarcode = "FIRST";
        pcb.CompleteInspection();
        var photo = new InspectionCapture(null, DateTimeOffset.Now, new(1, 1, 3, [0, 0, 0]), null, null);
        pcb.RecordInspectionCapture(photo);
        pcb.RecordInspectionCapture(photo with { BoltId = bolt });
        other.RecordInspectionCapture(photo);
        await history.FlushAsync();
        var before = store.LoadPcbs(directory).Single(row => row.Number == pcb.PcbNumber);
        if (failImageDelete)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = before.DatabaseFile }.ToString());
            connection.Open();
            using var block = connection.CreateCommand();
            block.CommandText = "CREATE TRIGGER block_image_delete BEFORE DELETE ON PcbImages BEGIN SELECT RAISE(ABORT, 'delete failed'); END";
            block.ExecuteNonQuery();
        }

        pcb.ClearInspectionResults();
        await history.FlushAsync();
        var current = store.LoadPcb(before);
        Assert.True(pcb.IsPlacementCompleted);
        Assert.Null(current.PcbBarcode);
        Assert.Equal(AssemblyResult.Pending, current.InspectionResult);
        Assert.Equal(AssemblyResult.Ng, current.Result);
        Assert.Empty(store.LoadPcbImages(current));
        Assert.Equal(failImageDelete ? 2 : 0, store.LoadPcbImages(before).Count);
        Assert.Equal(failImageDelete, history.SaveError is not null);

        pcb.RecordInspectionCapture(photo with { BoltId = bolt });
        pcb.CompleteInspection();
        await history.FlushAsync();
        current = store.LoadPcb(before);
        Assert.Equal(AssemblyResult.Ok, current.InspectionResult);
        Assert.Equal(AssemblyResult.Ng, current.FasteningResult);
        Assert.Equal(AssemblyResult.Ng, current.Result);
        Assert.Equal(curve.Torques, current.PickupBoltResults[bolt].TorqueCurve!.Torques);
        Assert.Equal(bolt, Assert.Single(store.LoadPcbImages(current)).BoltId);
        var unchanged = store.LoadPcbs(directory).Single(row => row.Number == other.PcbNumber);
        Assert.Null(Assert.Single(store.LoadPcbImages(unchanged)).BoltId);
    }

    [Fact]
    public async Task HeightHistoryRetainsRawPlaneLimitsAndVerdictAfterReload()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var store = services.GetRequiredService<MachineStore>();
        var settings = services.GetRequiredService<MachineSettings>();
        settings.PcbHistory.Directory = store.DatabaseFile + ".results";
        var assembly = services.GetRequiredService<InspectionStation>().Station.GetAssembly(HeatSinkSlot.HeatSink1);
        var boltId = VirtualTestSupport.BoltId(1);
        var plane = new HeightReferencePlane(DateTimeOffset.Now, new(0, 0, 10), new(10, 0, 11), new(0, 10, 12));
        var result = new BoltHeightResult(DateTimeOffset.Now, new(3, 4, 12.6), plane.HeightAt(3, 4), 1.4, 1.6);
        var alignment = new PcbAlignment(DateTimeOffset.Now,
            new(new(0, 0), new(1, 2), 0.001, 91.7), new(new(10, 0), new(11, 2), 0.002, 85.2));
        assembly.RecordAlignment(alignment);
        ProbeReading[] referenceReadings = [new(0.2, 9.8), new(0.43, 10.2)];
        ProbeReading[] boltReadings = [new(0.21, 12.4), new(0.47, 12.8)];
        assembly.RecordHeightReference(plane with { Point1 = plane.Point1 with { Readings = referenceReadings } });
        assembly.RecordHeight(boltId, result with { Sample = result.Sample with { Readings = boltReadings } });
        assembly.CompleteInspection();
        await history.FlushAsync();

        var reopened = new MachineStore(store.DatabaseFile);
        var record = Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory));
        Assert.Equal(plane, record.HeightReference);
        Assert.Equal(alignment, record.Alignment);
        Assert.Equal(result, Assert.Single(record.HeightResults).Value);
        Assert.Equal(1.5, record.HeightResults[boltId].Height, 8);
        Assert.True(record.HeightResults[boltId].Success);
        var loaded = reopened.LoadPcb(record);
        Assert.Equal(referenceReadings, loaded.HeightReference!.Point1.Readings);
        Assert.Equal(plane.Point1.Value, loaded.HeightReference.Point1.Value);
        Assert.Equal(alignment, loaded.Alignment);
        Assert.Equal(boltReadings, loaded.HeightResults[boltId].Sample.Readings);
        Assert.Equal(result.Height, loaded.HeightResults[boltId].Height);
        var details = services.GetRequiredService<PcbResultsViewModel>();
        details.Record = record;
        await details.LoadCurvesCommand.ExecutionTask!;
        Assert.Null(details.CurveLoadError);
        Assert.Equal(referenceReadings, details.Record!.HeightReference!.Point1.Readings);
        Assert.Equal(boltReadings, details.SelectedHeight!.Result.Sample.Readings);
        Assert.Empty(details.BoltResults); // Height results do not require a fastening result.

        assembly.ClearInspectionResults();
        Assert.Equal(result, record.HeightResults[boltId]); // Saved snapshots cannot change with runtime state.
        await history.FlushAsync();
        var cleared = Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory));
        Assert.Empty(cleared.HeightResults);
        Assert.Null(cleared.HeightReference);
        Assert.Null(cleared.Alignment);
        Assert.Equal(AssemblyResult.Pending, cleared.InspectionResult);
        details.Record = cleared;
        Assert.Empty(details.HeightResults);
        await details.ShutdownAsync();
    }

    [Fact]
    public async Task DataMatrixNgExclusionPersistsWithFailedReadAndPassingInspection()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        Assert.False(settings.InspectionGantry.ExcludeDataMatrixFromNg);
        settings.InspectionGantry.ExcludeDataMatrixFromNg = true;
        Assert.False(settings.InspectionGantry.SkipBoltPhotos);
        settings.InspectionGantry.SkipBoltPhotos = true;
        settings.PcbHistory.Directory = store.DatabaseFile + ".results";
        await store.SaveSettingsAsync(settings.Sections);
        var saved = new MachineStore(store.DatabaseFile).LoadSettings().Get<InspectionGantrySettings>();
        Assert.True(saved.ExcludeDataMatrixFromNg);
        Assert.True(saved.SkipBoltPhotos);
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var assembly = services.GetRequiredService<InspectionStation>().Station.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.IsDataMatrixNgExcluded = true;
        assembly.PcbBarcode = null;
        assembly.CompleteInspection();
        assembly.RecordInspectionCapture(new(null, DateTimeOffset.Now,
            new ImageFrame(1, 1, 3, [20, 20, 20]), new(0, 0, 1, 1), false));
        await history.FlushAsync();

        settings.InspectionGantry.ExcludeDataMatrixFromNg = false;
        var reopened = new MachineStore(store.DatabaseFile);
        var record = Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory));
        Assert.True(record.IsDataMatrixNgExcluded);
        Assert.Null(record.PcbBarcode);
        Assert.Equal(AssemblyResult.Ng, record.PcbBarcodeResult);
        Assert.Equal(AssemblyResult.Ok, record.InspectionResult);
        Assert.Equal(AssemblyResult.Ok, record.Result);
        var image = Assert.Single(reopened.LoadPcbImages(record));
        Assert.False(image.Success);
        Assert.Equal(UiText.Get("Not read"), new PcbInspectionImageItem(image, null, new Recipe()).Verdict);
    }

    [Fact]
    public async Task IpmFinalVerdictAndPreliminaryNgSurviveReload()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var store = services.GetRequiredService<MachineStore>();
        var directory = store.DatabaseFile + ".results";
        var settings = services.GetRequiredService<MachineSettings>();
        settings.PcbHistory.Directory = directory;
        settings.BoltFastening.PickupFinalResultOnly = true;
        var operation = services.GetRequiredService<OperationViewModel>();
        var assembly = services.GetRequiredService<BoltFasteningStation>().Station.GetAssembly(HeatSinkSlot.HeatSink1);
        var boltId = VirtualTestSupport.BoltId(1);
        var controller = new BoltControllerData("COM9", 1, 1, 250, 2, 2, 200, 0, 0, 360, 1, 0, 0, 0, 0, null);
        var preliminary = new BoltResult(false, 0.5)
        {
            Stage = BoltFasteningStage.Preliminary,
            RecordedAt = DateTimeOffset.Now,
            Controller = controller,
            IsPreliminaryNgExcluded = true,
        };
        assembly.RecordBolt(FasteningHead.Pickup, boltId, preliminary);
        Assert.Empty(operation.InspectionPanels[0].Bolts);
        await history.FlushAsync();
        var details = operation.PcbDetails;
        details.Record = Assert.Single(operation.PcbRecords);
        Assert.Equal(UiText.Get("Final tightening pending"), Assert.Single(details.BoltResults).Verdict);
        Assert.Equal("NG", Assert.Single(details.BoltStages).StageVerdict);
        assembly.RecordBolt(FasteningHead.Pickup, boltId, new(true, 8)
        {
            Stage = BoltFasteningStage.Final,
            RecordedAt = preliminary.RecordedAt.Value.AddSeconds(1),
            Controller = controller with { Angle3 = 720 },
            PreliminaryResult = preliminary,
        });
        assembly.CompleteFastening();
        assembly.CompleteInspection();
        await history.FlushAsync();

        var record = Assert.Single(VirtualTestSupport.OpenMachineStore(store.DatabaseFile).LoadPcbs(directory));
        Assert.Equal(AssemblyResult.Ok, record.FasteningResult);
        details.Record = record;
        await details.LoadCurvesCommand.ExecutionTask!;
        var row = Assert.Single(details.BoltResults);
        Assert.Equal("OK", row.Verdict);
        Assert.Equal(3, row.Result.TotalTurns);
        Assert.False(record.PickupBoltResults[boltId].PreliminaryResult!.Success);
        Assert.Equal(new[] { BoltFasteningStage.Preliminary, BoltFasteningStage.Final },
            details.BoltStages.Select(stage => stage.Result.Stage));
        Assert.Equal(new[] { "NG", "OK" }, details.BoltStages.Select(stage => stage.StageVerdict));
        await operation.ShutdownAsync();
    }

    [Fact]
    public async Task ExistingBoltResultsUseCurrentRecipeTorqueLimitsByIdAndStage()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var recipes = services.GetRequiredService<RecipeManager>();
        var settings = services.GetRequiredService<MachineSettings>();
        settings.BoltFastening.AcceptTorqueError335AtOrAboveTarget = true;
        var bolt = new BoltPoint { Head = FasteningHead.Pickup, MaximumTorque = 9, PreliminaryMaximumTorque = 1.5 };
        recipes.Current.Pcb.BoltPoints = [new() { MaximumTorque = 5 }, bolt];
        var controller = new BoltControllerData("COM9", 1, 1, 250, 1, 7.8, 200, 0, 0, 360, 1, 335, 0, 0, 0, null)
        {
            TorqueCompensationPercent = 100,
        };
        var legacy = System.Text.Json.JsonSerializer.Deserialize<BoltResult>(
            """{"Success":true,"Torque":9.3,"MaximumTorque":8.5}""")!;
        var final = legacy with
        {
            Stage = BoltFasteningStage.FinalBeforeRetightening,
            Controller = controller,
            PreliminaryResult = new(true, 1.6) { Stage = BoltFasteningStage.Preliminary, Controller = controller },
        };
        var repeat = legacy with { Stage = BoltFasteningStage.Retightening, Controller = controller, PreviousFinalResult = final };
        var details = services.GetRequiredService<PcbResultsViewModel>();
        var now = DateTimeOffset.Now;
        details.Record = new(1, now, now, recipes.Current.Name, HeatSinkSlot.HeatSink1, null,
            AssemblyResult.Ok, AssemblyResult.Ok, AssemblyResult.Ok, new Dictionary<Guid, BoltResult>(),
            new Dictionary<Guid, BoltResult> { [bolt.Id] = repeat }, [bolt.Id]);
        var row = Assert.Single(details.BoltResults);
        Assert.Equal($">{9:0.00}", row.Torque.Text);
        Assert.Equal(new[] { $">{1.5:0.00}", $">{9:0.00}", $">{9:0.00}" },
            details.BoltStages.Select(stage => stage.Torque.Text));

        bolt.MaximumTorque = 9.5;
        bolt.PreliminaryMaximumTorque = null;
        await recipes.SaveAsync(recipes.Current.Name);
        Assert.Equal(9.3.ToString("0.###"), row.Torque.Text);
        await recipes.LoadAsync(recipes.Current.Name);
        Assert.False(row.Torque.ShowMaximum);
        Assert.All(details.BoltStages, stage => Assert.False(stage.Torque.ShowMaximum));
        recipes.Current.Pcb.BoltPoints.Clear();
        recipes.Current.Pcb.BoltPoints.Add(new() { MaximumTorque = 5 });
        Assert.Equal(9.3.ToString("0.###"), row.Torque.Text);
        Assert.Same(repeat, row.Result);
        await details.ShutdownAsync();
    }

    [Fact]
    public async Task ResultHistoryPersistsEachStageCurveAndReloadsItForDetails()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var store = services.GetRequiredService<MachineStore>();
        var settings = services.GetRequiredService<MachineSettings>();
        settings.PcbHistory.Directory = store.DatabaseFile + ".results";
        var assembly = services.GetRequiredService<BoltFasteningStation>().Station.GetAssembly(HeatSinkSlot.HeatSink1);
        var boltId = VirtualTestSupport.BoltId(1);
        var preliminaryCurve = new AdcTorqueCurve(1, 30, [0, 0.5], 60, 0.5, 0.5, 1, 0);
        var finalCurve = new AdcTorqueCurve(2, 30, [0.5, 1], 60, 1, 1, 2, 0) { Angles = [0, 180] };
        var retighteningCurve = new AdcTorqueCurve(3, 30, [0.75, 1], 60, 1, 1, 3, 0) { Angles = [0, 45] };
        var preliminary = new BoltResult(true, 0.5)
        {
            Stage = BoltFasteningStage.Preliminary,
            ToolHead = FasteningHead.Shooting,
            ZFeedDistance = 1.25,
            TorqueCurve = preliminaryCurve,
        };
        PcbRecord? published = null;
        history.Saved += record => published = record;
        var firstFinal = new BoltResult(true, 1)
        {
            Stage = BoltFasteningStage.FinalBeforeRetightening,
            ToolHead = FasteningHead.Pickup,
            ZFeedDistance = 0.75,
            PreliminaryResult = preliminary,
            TorqueCurve = finalCurve,
        };
        assembly.RecordBolt(FasteningHead.Pickup, boltId, firstFinal);
        assembly.RecordBolt(FasteningHead.Pickup, boltId, new(true, 1)
        {
            Stage = BoltFasteningStage.Retightening,
            ToolHead = FasteningHead.Pickup,
            ZFeedDistance = 0,
            PreviousFinalResult = firstFinal,
            TorqueCurve = retighteningCurve,
        });
        await history.FlushAsync();

        Assert.NotNull(published);
        var details = services.GetRequiredService<PcbResultsViewModel>();
        details.Record = published;
        var stages = Assert.Single(details.BoltResults).StageResults.ToArray();
        Assert.Equal(3, stages.Length);
        Assert.All(stages, stage => Assert.Equal(boltId, stage.Result.BoltId));
        Assert.Same(preliminaryCurve, stages[0].Result.TorqueCurve);
        Assert.Same(finalCurve, stages[1].Result.TorqueCurve);
        Assert.Same(retighteningCurve, stages[2].Result.TorqueCurve);
        var selectedBolt = details.SelectedBolt;
        var selectedStage = details.BoltStages[0];
        details.SelectedBoltStage = selectedStage;
        var reopened = VirtualTestSupport.OpenMachineStore(store.DatabaseFile);
        var summary = Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory));
        Assert.False(summary.IsCurveDataLoaded);
        var summarizedBolt = summary.PickupBoltResults[boltId];
        Assert.Equal(boltId, summarizedBolt.BoltId);
        Assert.Equal(boltId, summarizedBolt.PreviousFinalResult!.BoltId);
        Assert.Equal(boltId, summarizedBolt.PreviousFinalResult.PreliminaryResult!.BoltId);
        Assert.Null(summarizedBolt.TorqueCurve);
        Assert.Null(summarizedBolt.PreviousFinalResult!.TorqueCurve);
        Assert.Null(summarizedBolt.PreviousFinalResult.PreliminaryResult!.TorqueCurve);
        details.Record = summary;
        await details.LoadCurvesCommand.ExecutionTask!;
        Assert.Null(details.CurveLoadError);
        Assert.True(details.Record.IsCurveDataLoaded);
        var restored = Assert.Single(details.BoltResults).StageResults.ToArray();
        Assert.All(restored, stage => Assert.Equal(boltId, stage.Result.BoltId));
        Assert.Equal(new[] { BoltFasteningStage.Preliminary, BoltFasteningStage.FinalBeforeRetightening,
            BoltFasteningStage.Retightening }, restored.Select(row => row.Result.Stage));
        Assert.Equal(preliminaryCurve.Torques, restored[0].Result.TorqueCurve!.Torques);
        Assert.Equal(finalCurve.Torques, restored[1].Result.TorqueCurve!.Torques);
        Assert.Equal(retighteningCurve.Torques, restored[2].Result.TorqueCurve!.Torques);
        Assert.Null(restored[0].Result.TorqueCurve!.Angles);
        Assert.Equal(finalCurve.Angles, restored[1].Result.TorqueCurve!.Angles);
        Assert.Equal(retighteningCurve.Angles, restored[2].Result.TorqueCurve!.Angles);
        Assert.Equal(new double?[] { 1.25, 0.75, 0 }, restored.Select(row => row.Result.ZFeedDistance));
        Assert.Equal(new[] { UiText.Get(FasteningHead.Shooting), UiText.Get(FasteningHead.Pickup),
            UiText.Get(FasteningHead.Pickup) }, restored.Select(row => row.HeadLabel));
        Assert.Equal(30, restored[1].Result.TorqueCurve!.SampleMilliseconds);
        Assert.Equal(60, restored[1].Result.TorqueCurve!.FasteningMilliseconds);
        Assert.Equal(0, restored[1].Result.TorqueCurve!.ReceivedAt);
        Assert.NotSame(finalCurve, restored[1].Result.TorqueCurve);
        Assert.Same(selectedBolt, details.SelectedBolt);
        Assert.Same(selectedStage, details.SelectedBoltStage);
        Assert.Equal(preliminaryCurve.Torques, details.SelectedBoltStage!.Result.TorqueCurve!.Torques);

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = details.Record.DatabaseFile, Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT Value FROM Pcbs WHERE Number=$pcb";
        query.Parameters.AddWithValue("$pcb", details.Record.Number);
        Assert.DoesNotContain("\"TorqueCurve\":", (string)query.ExecuteScalar()!);
        query.CommandText = "SELECT COUNT(*) FROM PcbBoltCurves WHERE PcbNumber=$pcb";
        Assert.Equal(3L, query.ExecuteScalar());
    }

    [Fact]
    public void SeparateCurvesKeepResultOwnershipAndRollBackWithFailedSaves()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var directory = store.DatabaseFile + ".results";
        var file = Path.Combine(directory, "PCB-2026-10.db");
        var boltId = VirtualTestSupport.BoltId(1);
        var shooting = new BoltResult(true, 8)
        {
            TorqueCurve = new(1, 5, [0, 4, 8], 15, 8, 8, 1, 0) { Angles = [0, 90, 180] },
        };
        var pickup = new BoltResult(true, 2)
        {
            TorqueCurve = new(2, 5, [0, 1, 2], 15, 2, 2, 2, 0),
        };
        var record = new PcbRecord(1, DateTimeOffset.Now, DateTimeOffset.Now, "Default", HeatSinkSlot.HeatSink1,
            "ORIGINAL", AssemblyResult.Ok, AssemblyResult.Ok, AssemblyResult.Pending,
            new Dictionary<Guid, BoltResult> { [boltId] = shooting },
            new Dictionary<Guid, BoltResult> { [boltId] = pickup }, [boltId])
        {
            DatabaseFile = file,
        };
        store.SavePcb(file, record);
        store.SavePcb(file, record with { Number = 2 });
        var summary = store.LoadPcbs(directory).Single(row => row.Number == record.Number);
        Assert.Null(summary.ShootingBoltResults[boltId].TorqueCurve);
        Assert.Null(summary.PickupBoltResults[boltId].TorqueCurve);
        Assert.Throws<InvalidOperationException>(() => store.SavePcb(file, summary));

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, ForeignKeys = true,
        }.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = """
            CREATE TRIGGER FailCurveSave BEFORE INSERT ON PcbBoltCurves
            BEGIN SELECT RAISE(ABORT, 'Graph write failed'); END;
            """;
        query.ExecuteNonQuery();
        var failure = Assert.Throws<DbUpdateException>(() => store.SavePcb(file, record with { PcbBarcode = "CHANGED" }));
        Assert.Contains("Graph write failed", failure.GetBaseException().Message);
        var restored = store.LoadPcb(summary);
        Assert.Equal("ORIGINAL", restored.PcbBarcode);
        Assert.Equal(shooting.TorqueCurve.Torques, restored.ShootingBoltResults[boltId].TorqueCurve!.Torques);
        Assert.Equal(shooting.TorqueCurve.Angles, restored.ShootingBoltResults[boltId].TorqueCurve!.Angles);
        Assert.Equal(pickup.TorqueCurve.Torques, restored.PickupBoltResults[boltId].TorqueCurve!.Torques);
        query.CommandText = "DROP TRIGGER FailCurveSave";
        query.ExecuteNonQuery();

        store.SavePcb(file, restored with
        {
            ShootingBoltResults = new Dictionary<Guid, BoltResult> { [boltId] = new(true, null, BoltResultSource.Manual) },
            PickupBoltResults = new Dictionary<Guid, BoltResult>(),
        });
        restored = store.LoadPcb(summary);
        Assert.Null(restored.ShootingBoltResults[boltId].TorqueCurve);
        Assert.Empty(restored.PickupBoltResults);
        query.CommandText = "SELECT COUNT(*) FROM PcbBoltCurves WHERE PcbNumber=1";
        Assert.Equal(0L, query.ExecuteScalar());
        query.CommandText = "SELECT COUNT(*) FROM PcbBoltCurves WHERE PcbNumber=2";
        Assert.Equal(2L, query.ExecuteScalar());
        var image = new PcbInspectionImage(boltId, record.CreatedAt, new(0, 0, 1, 1), true, null, [1]);
        var orphan = Assert.Throws<DbUpdateException>(() => store.SavePcbImage(file, 999, image));
        Assert.Equal(787, Assert.IsType<SqliteException>(orphan.InnerException).SqliteExtendedErrorCode);
        store.SavePcbImage(file, 2, image);
        query.CommandText = "DELETE FROM Pcbs WHERE Number=2";
        query.ExecuteNonQuery();
        query.CommandText = "SELECT COUNT(*) FROM PcbBoltCurves";
        Assert.Equal(0L, query.ExecuteScalar());
        query.CommandText = "SELECT COUNT(*) FROM PcbImages";
        Assert.Equal(0L, query.ExecuteScalar());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingCurveLoadDoesNotReplaceLiveResultsOrAClosedSelection(bool closeSelection)
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var store = services.GetRequiredService<MachineStore>();
        var details = services.GetRequiredService<PcbResultsViewModel>();
        var directory = store.DatabaseFile + ".results";
        var file = Path.Combine(directory, "PCB-2026-10.db");
        var boltId = VirtualTestSupport.BoltId(1);
        var record = new PcbRecord(1, DateTimeOffset.Now, DateTimeOffset.Now, "Default", HeatSinkSlot.HeatSink1,
            null, AssemblyResult.Pending, AssemblyResult.Pending, AssemblyResult.Pending,
            new Dictionary<Guid, BoltResult>
            {
                [boltId] = new(true, 4) { TorqueCurve = new(1, 5, [0, 4], 10, 4, 4, 1, 0) },
            },
            new Dictionary<Guid, BoltResult>(), [boltId])
        {
            DatabaseFile = file,
        };
        store.SavePcb(file, record);
        var summary = Assert.Single(store.LoadPcbs(directory));
        var paused = new VirtualTestSupport.PausedSynchronizationContext();
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(paused);
            details.Record = summary;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        var pending = details.LoadCurvesCommand.ExecutionTask!;
        try
        {
            Assert.True(await VirtualTestSupport.WaitUntilAsync(() => paused.HasPending, TimeSpan.FromSeconds(2)));
            var live = record with
            {
                ShootingBoltResults = new Dictionary<Guid, BoltResult>
                {
                    [boltId] = new(true, 8) { TorqueCurve = new(2, 5, [0, 8], 10, 8, 8, 2, 0) },
                },
            };
            details.Record = closeSelection ? null : live;
            var shutdown = details.ShutdownAsync();
            Assert.False(shutdown.IsCompleted);
            paused.Release();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Same(closeSelection ? null : live, details.Record);
            Assert.Null(details.CurveLoadError);
            if (!closeSelection)
                Assert.Equal(new double[] { 0, 8 }, details.SelectedBoltStage!.Result.TorqueCurve!.Torques);
        }
        finally
        {
            paused.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task DataMatrixThresholdAndDilationSurviveHistoryWriterAndReload()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = store.DatabaseFile + ".results";
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var assembly = services.GetRequiredService<InspectionStation>().Station.GetAssembly(HeatSinkSlot.HeatSink2);
        assembly.PcbBarcode = "PCB-DOTS-123";
        assembly.RecordInspectionCapture(new(null, DateTimeOffset.Now,
            new ImageFrame(1, 1, 3, [20, 20, 20]), new(0, 0, 1, 1), true,
            Barcode: "PCB-DOTS-123", Threshold: 55, Dilated: true));
        await history.FlushAsync();
        var reopened = new MachineStore(store.DatabaseFile);
        var record = Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory));
        var image = Assert.Single(reopened.LoadPcbImages(record));
        Assert.Equal(55, image.Threshold);
        Assert.True(image.Dilated);
        Assert.Equal("PCB-DOTS-123", image.Barcode);
        Assert.True(image.Success);
        var details = new PcbInspectionImageItem(image, null, new Recipe()).Details;
        Assert.Contains("55", details);
        Assert.Contains(UiText.Get(" · Dilate ON"), details);
    }

    [Fact]
    public async Task ProductionCountsClearWithoutChangingPcbHistory()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = Path.Combine(Path.GetTempPath(), $"PCB-counts-{Guid.NewGuid():N}");
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var view = services.GetRequiredService<OperationViewModel>();
        var recipes = view.Recipes;
        await recipes.SaveAsync("Default");
        var inspection = services.GetRequiredService<InspectionStation>();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var assembly = inspection.Station.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.PcbBarcode = null;
        await history.FlushAsync();
        Assert.Single(view.PcbRecords);
        Assert.Equal(0, recipes.Counts.TotalCount); // A partial NG result is not a completed PCB.

        await recipes.RecordProductionAsync(1, 2);
        Assert.Equal(3, recipes.Counts.TotalCount);
        Assert.Equal(new ProductionCounts(1, 2), recipes.Counts);
        assembly.PcbBarcode = null;
        await history.FlushAsync();
        Assert.Equal(3, recipes.Counts.TotalCount);

        // Save-as starts its own total; overwriting recipe settings must retain that total.
        await recipes.SaveAsync("Other");
        Assert.Equal(new ProductionCounts(0, 0), recipes.Counts);
        await recipes.RecordProductionAsync(2, 1);
        await recipes.SaveAsync("Other");
        Assert.Equal(new ProductionCounts(2, 1), recipes.Counts);
        await recipes.LoadAsync("DEFAULT");
        Assert.Equal(new ProductionCounts(1, 2), recipes.Counts);

        var reopened = new RecipeManager(new MachineStore(store.DatabaseFile), new());
        await reopened.LoadAsync("Default");
        Assert.Equal(recipes.Counts, reopened.Counts);

        var record = Assert.Single(view.PcbRecords);
        await view.ClearCountsCommand.ExecuteAsync(null);
        Assert.Equal(new ProductionCounts(0, 0), recipes.Counts);
        Assert.Equal(record, Assert.Single(view.PcbRecords));
        Assert.Equal(record.Number, Assert.Single(store.LoadPcbs(settings.PcbHistory.Directory)).Number);

        await reopened.LoadAsync("Default");
        Assert.Equal(new ProductionCounts(0, 0), reopened.Counts);
        await reopened.LoadAsync("Other");
        Assert.Equal(new ProductionCounts(2, 1), reopened.Counts);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => recipes.RecordProductionAsync(1, 0)));
        Assert.Equal(new ProductionCounts(4, 0), recipes.Counts);
        await reopened.LoadAsync("Default");
        Assert.Equal(recipes.Counts, reopened.Counts);

        using var connection = new SqliteConnection($"Data Source={store.DatabaseFile}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER FailCountClear BEFORE DELETE ON ProductionCounts BEGIN SELECT RAISE(ABORT, 'count reset failed'); END";
        command.ExecuteNonQuery();
        await view.ClearCountsCommand.ExecuteAsync(null);
        Assert.NotNull(view.CountResetError);
        Assert.Equal(new ProductionCounts(4, 0), recipes.Counts);
        Assert.Equal(recipes.Counts, store.LoadProductionCounts("Default"));
    }

    [Fact]
    public void ProductionCountsPersistPerRecipeWithoutCaseDuplicates()
    {
        var original = VirtualTestSupport.OpenMachineStore();
        original.SaveRecipe(new Recipe { Name = "Existing" });

        var updated = new MachineStore(original.DatabaseFile);
        Assert.Equal("Existing", updated.LoadRecipe("Existing").Name);
        Assert.Equal(new ProductionCounts(0, 0), updated.LoadProductionCounts("Existing"));
        Assert.Equal(new ProductionCounts(1, 2), updated.AddProductionCounts("Existing", 1, 2));
        Assert.Equal(new ProductionCounts(3, 3), updated.AddProductionCounts("EXISTING", 2, 1));
        Assert.Equal(new ProductionCounts(3, 3), new MachineStore(original.DatabaseFile).LoadProductionCounts("Existing"));
    }

    [Fact]
    public void EmptyBoltGuidCannotOverwriteSavedDataMatrixImage()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var file = Path.Combine(store.DatabaseFile + ".results", "PCB-2026-09.db");
        var capturedAt = DateTimeOffset.Now;
        var record = new PcbRecord(1, capturedAt, capturedAt, "Default", HeatSinkSlot.HeatSink1,
            "PCB-123", AssemblyResult.Ok, AssemblyResult.Pending, AssemblyResult.Pending,
            new Dictionary<Guid, BoltResult>(), new Dictionary<Guid, BoltResult>(), [])
        {
            DatabaseFile = file,
        };
        store.SavePcb(file, record);
        var dataMatrix = new PcbInspectionImage(null, capturedAt, new(0, 0, 1, 1), true, "PCB-123", [1, 2, 3]);
        store.SavePcbImage(file, record.Number, dataMatrix);

        var invalid = dataMatrix with { BoltId = Guid.Empty, Barcode = null, Success = false, Png = [4, 5, 6] };
        Assert.Throws<ArgumentException>(() => store.SavePcbImage(file, record.Number, invalid));
        var saved = Assert.Single(store.LoadPcbImages(record));
        Assert.Null(saved.BoltId);
        Assert.Equal(dataMatrix.Barcode, saved.Barcode);
        Assert.True(saved.Success);
        Assert.Equal(dataMatrix.Png, saved.Png);

        var boltImage = invalid with { BoltId = Guid.NewGuid() };
        store.SavePcbImage(file, record.Number, boltImage);
        var images = store.LoadPcbImages(record);
        Assert.Equal(2, images.Count);
        Assert.Null(images[0].BoltId);
        Assert.Equal(dataMatrix.Png, images[0].Png);
        Assert.Equal(boltImage.BoltId, images[1].BoltId);
        Assert.Equal(boltImage.Png, images[1].Png);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ControllerVerdictAndMeasuredTurnsSurviveHistoryReload(bool dryRun)
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = Path.Combine(Path.GetTempPath(), $"PCB-turns-{Guid.NewGuid():N}");
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var recipe = services.GetRequiredService<RecipeManager>().Current;
        recipe.Pcb.BoltPoints = [new(), new() { Head = FasteningHead.Pickup }];
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var assembly = services.GetRequiredService<BoltFasteningStation>().Station.GetAssembly(HeatSinkSlot.HeatSink1);
        foreach (var bolt in recipe.Pcb.BoltPoints)
        {
            assembly.RecordBolt(bolt.Head, bolt.Id, new(true, dryRun ? null : 8,
                dryRun ? BoltResultSource.DryRun : BoltResultSource.Controller)
            {
                Controller = dryRun ? null : new("Virtual", 1, 1, 1000, 1, 8, 800, 100, 200, 1800, 1, 0, 0, 1, 0, null),
            });
        }
        assembly.CompleteFastening();
        assembly.CompleteInspection();
        await history.FlushAsync();

        var record = Assert.Single(new MachineStore(store.DatabaseFile).LoadPcbs(settings.PcbHistory.Directory));
        Assert.Equal(dryRun ? AssemblyResult.Ng : AssemblyResult.Ok, record.FasteningResult);
        Assert.Equal(AssemblyResult.Ok, record.InspectionResult);
        Assert.Equal(dryRun ? AssemblyResult.Ng : AssemblyResult.Ok, record.Result);
        Assert.Equal(dryRun ? (double?)null : 5, Assert.Single(record.PickupBoltResults).Value.TotalTurns);
        var details = services.GetRequiredService<PcbResultsViewModel>();
        details.Record = record;
        Assert.All(details.BoltResults, row =>
        {
            Assert.Equal(dryRun ? UiText.Get("Dry run · NG") : "OK", row.Verdict);
        });
        await details.LoadImagesCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task SixNamedBoltsKeepSeparateResultsAfterRecipeReloadAndReordering()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var recipe = new Recipe();
        for (var index = 0; index < 6; index++)
        {
            recipe.Pcb.BoltPoints.Add(new()
            {
                Name = index == 5 ? null : "고정",
                Head = index < 4 ? FasteningHead.Shooting : FasteningHead.Pickup,
            });
        }
        store.SaveRecipe(recipe);
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = Path.Combine(Path.GetTempPath(), $"PCB-six-bolts-{Guid.NewGuid():N}");
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var recipes = services.GetRequiredService<RecipeManager>();
        await recipes.LoadAsync(recipe.Name);
        var bolts = recipes.Current.Pcb.GetFasteningPoints(settings.BoltFastening.FirstFasteningHead).ToArray();
        Assert.Equal(6, bolts.Select(bolt => bolt.Id).Distinct().Count());
        Assert.DoesNotContain(bolts, bolt => bolt.Id == Guid.Empty);

        var history = services.GetRequiredService<PcbHistoryWriter>();
        var assembly = services.GetRequiredService<BoltFasteningStation>().Station.GetAssembly(HeatSinkSlot.HeatSink1);
        bolts[0].Name = "작업 중 변경";
        for (var index = 0; index < bolts.Length; index++)
        {
            assembly.RecordBolt(bolts[index].Head, bolts[index].Id,
                new(index != 4, index == 4 ? null : 8 + index, Error: index == 4 ? "ADC response error" : null));
        }
        assembly.CompleteFastening();
        assembly.RecordInspectionCapture(new(bolts[4].Id, DateTimeOffset.Now,
            new ImageFrame(2, 1, 6, [0, 0, 255, 0, 255, 0]), null, null));
        recipes.Current.Pcb.BoltPoints.Move(0, 5);
        bolts[4].Name = "변경된 이름";
        await recipes.SaveAsync(recipe.Name);
        await history.FlushAsync();

        var reopened = new MachineStore(store.DatabaseFile);
        var record = Assert.Single(reopened.LoadPcbs(settings.PcbHistory.Directory));
        Assert.Equal(4, record.ShootingBoltResults.Count);
        Assert.Equal(2, record.PickupBoltResults.Count);
        Assert.Equal(AssemblyResult.Ng, record.FasteningResult);
        Assert.Equal(bolts.Select(bolt => bolt.Id), record.BoltIds);
        Assert.Equal(bolts.Select(bolt => bolt.Id).Order(), reopened.LoadRecipe(recipe.Name).Pcb.BoltPoints.Select(bolt => bolt.Id).Order());
        using (var connection = new SqliteConnection($"Data Source={record.DatabaseFile};Mode=ReadOnly"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM Pcbs WHERE Number=$number";
            command.Parameters.AddWithValue("$number", record.Number);
            var json = (string)command.ExecuteScalar()!;
            using var saved = System.Text.Json.JsonDocument.Parse(json);
            Assert.All(saved.RootElement.GetProperty(nameof(PcbRecord.ShootingBoltResults)).EnumerateObject(),
                result => Assert.True(Guid.TryParse(result.Name, out var id) && id != Guid.Empty));
            Assert.All(saved.RootElement.GetProperty(nameof(PcbRecord.PickupBoltResults)).EnumerateObject(),
                result => Assert.True(Guid.TryParse(result.Name, out var id) && id != Guid.Empty));
        }

        var details = services.GetRequiredService<PcbResultsViewModel>();
        details.Record = record;
        await details.LoadCurvesCommand.ExecutionTask!;
        record = details.Record!;
        Assert.Equal(6, details.BoltResults.Count);
        for (var index = 0; index < bolts.Length; index++)
        {
            var row = details.BoltResults[index];
            Assert.Equal(bolts[index].Id, row.BoltId);
            Assert.Equal(index + 1, row.Ordinal);
            Assert.Equal(bolts[index].Head, row.Head);
            Assert.Equal(index != 4, row.Result.Success);
            Assert.Equal(index == 4 ? null : (double?)(8 + index), row.Result.Torque);
            Assert.Equal(index switch
            {
                0 => "작업 중 변경",
                4 => "변경된 이름",
                5 => "Bolt 6",
                _ => "고정",
            }, row.BoltLabel);
        }
        details.SelectedBolt = details.BoltResults[4];
        Assert.Equal("ADC response error", details.SelectedBolt.Result.Error);
        Assert.True(details.BoltResults[5].Result.Success);
        await details.LoadImagesCommand.ExecuteAsync(null);
        Assert.Equal(bolts[4].Id, details.SelectedImage?.Record.BoltId);
        Assert.Equal("변경된 이름", details.SelectedImage?.Title);
        bolts[4].Name = null;
        Assert.Equal("Bolt 5", details.SelectedBolt.BoltLabel);
        Assert.Equal("Bolt 5", details.SelectedImage?.Title);
        bolts[4].Name = "변경된 이름";
        var selectedImage = details.SelectedImage;
        details.SelectedBolt = details.BoltResults[0];
        Assert.Null(details.SelectedImage);
        details.SelectedImage = selectedImage;
        Assert.Equal(bolts[4].Id, details.SelectedBolt?.BoltId);
        var dataMatrix = selectedImage! with { Record = selectedImage.Record with { BoltId = null } };
        details.SelectedImage = dataMatrix;
        Assert.Null(details.SelectedBolt);
        Assert.Same(dataMatrix, details.SelectedImage);
        details.Record = record with { UpdatedAt = record.UpdatedAt.AddSeconds(1) };
        Assert.Null(details.SelectedBolt);
        Assert.Null(details.SelectedBoltStage);
        Assert.Same(dataMatrix, details.SelectedImage);
        details.SelectedImage = selectedImage;

        var other = store.LoadRecipe(recipe.Name);
        other.Name = "Other";
        foreach (var bolt in other.Pcb.BoltPoints)
            bolt.Name = "Other recipe bolt";
        store.SaveRecipe(other);
        await recipes.LoadAsync("Other");
        Assert.Equal("Bolt 5", details.SelectedBolt?.BoltLabel);
        Assert.Equal("Bolt 5", details.SelectedImage?.Title);
        details.Record = record with { UpdatedAt = record.UpdatedAt.AddSeconds(1) };
        Assert.Equal(bolts[4].Id, details.SelectedBolt?.BoltId);
        Assert.Equal("Bolt 5", details.SelectedBolt?.BoltLabel);
        await details.LoadImagesCommand.ExecuteAsync(null);
        Assert.Equal("Bolt 5", details.SelectedImage?.Title);

        details.Record = record with
        {
            ShootingBoltResults = new Dictionary<Guid, BoltResult>(),
            PickupBoltResults = new Dictionary<Guid, BoltResult>(),
        };
        Assert.Empty(details.BoltResults);
    }

    [Fact]
    public async Task LockedDatabaseDoesNotBlockAssemblyCreationOrResultCollection()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = Path.Combine(Path.GetTempPath(), $"PCB-locked-{Guid.NewGuid():N}");
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var work = services.GetRequiredService<PcbPlacer>().Station;
        var snapshots = new List<PcbRecord>();
        history.Saved += snapshots.Add;

        using var connection = new SqliteConnection($"Data Source={store.DatabaseFile}");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        var collect = Task.Run(() =>
        {
            var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
            assembly.RecordBolt(FasteningHead.Pickup, VirtualTestSupport.BoltId(1), new(false, null, Error: "First result"));
            assembly.RecordBolt(FasteningHead.Pickup, VirtualTestSupport.BoltId(1), new(true, 8));
            return assembly;
        });
        try
        {
            var assembly = await collect.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(assembly.PcbNumber);
            Assert.Equal(3, history.PendingCount);
        }
        finally
        {
            transaction.Rollback();
            await collect;
        }

        await history.FlushAsync();
        Assert.Equal(0, history.PendingCount);
        Assert.Equal(3, snapshots.Count);
        Assert.Empty(snapshots[0].PickupBoltResults);
        Assert.Equal("First result", snapshots[1].PickupBoltResults[VirtualTestSupport.BoltId(1)].Error);
        Assert.True(snapshots[2].PickupBoltResults[VirtualTestSupport.BoltId(1)].Success);
        var saved = Assert.Single(store.LoadPcbs(settings.PcbHistory.Directory));
        Assert.Equal(1, saved.Number);
        Assert.Equal(8, saved.PickupBoltResults[VirtualTestSupport.BoltId(1)].Torque);
        Assert.Equal(AssemblyResult.Ng, saved.FasteningResult); // Existing overwrite/sticky NG policy stays intact.
    }

    [Fact]
    public async Task DisposalWaitsForQueuedResultsToReachTheDatabase()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = Path.Combine(Path.GetTempPath(), $"PCB-exit-{Guid.NewGuid():N}");
        var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        _ = services.GetRequiredService<PcbHistoryWriter>();
        using var connection = new SqliteConnection($"Data Source={store.DatabaseFile}");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        var assembly = services.GetRequiredService<BoltFasteningStation>().Station.GetAssembly(HeatSinkSlot.HeatSink1);
        assembly.RecordBolt(FasteningHead.Pickup, VirtualTestSupport.BoltId(1), new(true, 8.2));
        var closing = services.DisposeAsync().AsTask();
        try
        {
            Assert.False(closing.IsCompleted);
        }
        finally
        {
            transaction.Rollback();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
        }
        var record = Assert.Single(store.LoadPcbs(settings.PcbHistory.Directory));
        Assert.Equal(8.2, record.PickupBoltResults[VirtualTestSupport.BoltId(1)].Torque);
    }

    [Fact]
    public async Task CounterFailureIsReportedAndTheNextRecordCanAllocateANumber()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = Path.Combine(Path.GetTempPath(), $"PCB-counter-{Guid.NewGuid():N}");
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var work = services.GetRequiredService<PcbPlacer>().Station;
        using (var connection = new SqliteConnection($"Data Source={store.DatabaseFile}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER FailCounter BEFORE UPDATE ON PcbCounter BEGIN SELECT RAISE(ABORT, 'counter write failed'); END";
            command.ExecuteNonQuery();
        }

        var assembly = work.GetAssembly(HeatSinkSlot.HeatSink1);
        await history.FlushAsync();
        Assert.Contains("counter write failed", history.SaveError);
        Assert.Null(assembly.PcbNumber);
        Assert.Equal(0, history.PendingCount);

        using (var connection = new SqliteConnection($"Data Source={store.DatabaseFile}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TRIGGER FailCounter";
            command.ExecuteNonQuery();
        }
        await history.FlushAsync();
        Assert.Null(assembly.PcbNumber);
        assembly.RecordBolt(FasteningHead.Pickup, VirtualTestSupport.BoltId(2), new(true, 8.1));
        await history.FlushAsync();
        Assert.Equal(0, history.PendingCount);
        Assert.Equal(1, assembly.PcbNumber);
        var saved = Assert.Single(store.LoadPcbs(settings.PcbHistory.Directory));
        Assert.Equal(8.1, saved.PickupBoltResults[VirtualTestSupport.BoltId(2)].Torque);
        Assert.Equal(2, store.NextPcbNumber(settings.PcbHistory.Directory));
    }

    [Fact]
    public async Task FailedImageIsSkippedAndLaterResultsAndImagesAreSaved()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = Path.Combine(Path.GetTempPath(), $"PCB-unwritable-{Guid.NewGuid():N}");
        File.WriteAllText(settings.PcbHistory.Directory, "A file blocks creation of the results folder.");
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var view = services.GetRequiredService<OperationViewModel>();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var work = services.GetRequiredService<InspectionStation>();
        var assembly = work.Station.GetAssembly(HeatSinkSlot.HeatSink1);
        try
        {
            await history.FlushAsync();
            Assert.Equal(1, assembly.PcbNumber);
            Assert.NotNull(history.SaveError);
            await view.ResetCommand.ExecuteAsync(null);
            Assert.Null(history.SaveError);
            Assert.Contains(services.GetRequiredService<ApplicationLog>().Snapshot(), entry =>
                entry.Level == "ERROR" && entry.Source == typeof(PcbHistoryWriter).FullName
                && entry.Message.Contains("PCB 1 save failed") && entry.Detail is not null);
            assembly.RecordInspectionCapture(new(VirtualTestSupport.BoltId(1), DateTimeOffset.Now,
                new ImageFrame(1, 1, 3, [42, 42, 42]), null, null));
            await history.FlushAsync();
            Assert.NotNull(history.SaveError);
            Assert.Equal(0, history.PendingCount);
            Assert.Equal(MachineAlarm.None, services.GetRequiredService<MachineState>().Alarm);
        }
        finally
        {
            File.Delete(settings.PcbHistory.Directory);
        }

        await history.FlushAsync();
        Assert.Empty(store.LoadPcbs(settings.PcbHistory.Directory));
        assembly.RecordFiducialFailure("Fiducial 1: multiple marks", excludeFromNg: true);
        var pixels = new byte[] { 0, 0, 255, 0, 255, 0 };
        assembly.RecordInspectionCapture(new(VirtualTestSupport.BoltId(2), DateTimeOffset.Now,
            new ImageFrame(2, 1, 6, pixels), null, null));
        Array.Clear(pixels);
        assembly.CompleteInspection();
        await history.FlushAsync();
        Assert.Equal(0, history.PendingCount);
        var record = Assert.Single(store.LoadPcbs(settings.PcbHistory.Directory));
        Assert.Equal(1, record.Number);
        Assert.Equal(AssemblyResult.Ok, record.InspectionResult);
        Assert.Null(record.Alignment);
        Assert.Equal("Fiducial 1: multiple marks", record.FiducialError);
        Assert.True(record.IsFiducialNgExcluded);
        var image = Assert.Single(store.LoadPcbImages(record));
        Assert.Equal(VirtualTestSupport.BoltId(2), image.BoltId);
        using var stream = new MemoryStream(image.Png);
        var decoded = new System.Windows.Media.Imaging.FormatConvertedBitmap(
            System.Windows.Media.Imaging.BitmapFrame.Create(stream), System.Windows.Media.PixelFormats.Bgr24, null, 0);
        var restored = new byte[6];
        decoded.CopyPixels(restored, 6, 0);
        Assert.Equal(new byte[] { 0, 0, 255, 0, 255, 0 }, restored);
        Assert.Equal(2, store.NextPcbNumber(settings.PcbHistory.Directory));
        await view.ShutdownAsync();
    }

    [Fact]
    public async Task CounterAllocatesUniqueNumbersAndContinuesAcrossReopen()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new PcbHistorySettings { Directory = store.DatabaseFile + ".results" };
        store.SaveSettings([settings]);
        store.SaveRecipe(new Recipe { Name = "Existing" });

        store = new(store.DatabaseFile);
        Assert.Equal(1, store.NextPcbNumber(settings.Directory));
        var secondWriter = new MachineStore(store.DatabaseFile);
        var numbers = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(index => Task.Run(() => (index % 2 == 0 ? store : secondWriter).NextPcbNumber(settings.Directory))));
        Assert.Equal(Enumerable.Range(2, 8).Select(number => (long)number), numbers.Order());
        var reopened = new MachineStore(store.DatabaseFile);
        Assert.Equal(10, reopened.NextPcbNumber(settings.Directory));
        Assert.Equal(settings.Directory, reopened.LoadSettings().Get<PcbHistorySettings>().Directory);
        Assert.Equal("Existing", Assert.Single(reopened.RecipeNames));
        using var db = new SqliteConnection($"Data Source={store.DatabaseFile}");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Pcbs'";
        Assert.Equal(0L, query.ExecuteScalar()); // Main DB holds only the counter, not results.
    }

    [Fact]
    public void EarlierMonthlyFileKeepsBoltResultsAndPhotosWhenGraphTablesAreAdded()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var directory = store.DatabaseFile + ".results";
        var file = Path.Combine(directory, "PCB-2026-09.db");
        var boltId = VirtualTestSupport.BoltId(1);
        var created = DateTimeOffset.Now;
        var record = new PcbRecord(1, created, created, "Default", HeatSinkSlot.HeatSink1, null,
            AssemblyResult.Pending, AssemblyResult.Ok, AssemblyResult.Pending,
            new Dictionary<Guid, BoltResult> { [boltId] = new(true, 8) }, new Dictionary<Guid, BoltResult>(), [boltId]);
        store.SavePcb(file, record);
        store.SavePcbImage(file, record.Number, new(boltId, created, null, null, null, [1, 2]));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file }.ToString());
        connection.Open();
        using var fixture = connection.CreateCommand();
        fixture.CommandText = """
            DROP TABLE PcbBoltCurves;
            DROP TABLE PcbHeightCurves;
            UPDATE Pcbs SET Value = replace(Value, '"ShootingBoltResults":', '"PcbBoltResults":');
            """;
        fixture.ExecuteNonQuery();

        var summary = Assert.Single(store.LoadPcbs(directory));
        var loaded = store.LoadPcb(summary);
        Assert.Equal(boltId, summary.ShootingBoltResults[boltId].BoltId);
        Assert.Equal(boltId, loaded.ShootingBoltResults[boltId].BoltId);
        Assert.Equal(8, loaded.ShootingBoltResults[boltId].Torque);
        Assert.Null(loaded.ShootingBoltResults[boltId].TorqueCurve);
        var curve = new AdcTorqueCurve(1, 5, [0, 8], 10, 8, 8, 1, 0);
        store.SavePcb(file, loaded with
        {
            ShootingBoltResults = new Dictionary<Guid, BoltResult> { [boltId] = loaded.ShootingBoltResults[boltId] with { TorqueCurve = curve } },
        });
        Assert.Equal(curve.Torques, store.LoadPcb(summary).ShootingBoltResults[boltId].TorqueCurve!.Torques);
        Assert.Equal(new byte[] { 1, 2 }, Assert.Single(store.LoadPcbImages(loaded)).Png);
    }

    [Fact]
    public void MonthlyFilesKeepOldResultsAndPageNewestFirst()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var directory = Path.Combine(Path.GetTempPath(), $"PCB-history-{Guid.NewGuid():N}");
        var september = new DateTimeOffset(2026, 9, 30, 23, 59, 59, TimeSpan.FromHours(9));
        var october = september.AddSeconds(2);
        var first = new PcbRecord(store.NextPcbNumber(directory), september, september, "Recipe A",
            HeatSinkSlot.HeatSink1, null, AssemblyResult.Pending, AssemblyResult.Pending,
            AssemblyResult.Pending, new System.Collections.Generic.Dictionary<Guid, BoltResult>(),
            new System.Collections.Generic.Dictionary<Guid, BoltResult>(),
            [VirtualTestSupport.BoltId(1), VirtualTestSupport.BoltId(2)]);
        var oldFile = Path.Combine(directory, "PCB-2026-09.db");
        var newFile = Path.Combine(directory, "PCB-2026-10.db");
        store.SavePcb(oldFile, first);
        Assert.Empty(store.LoadPcbImages(first with { DatabaseFile = oldFile }));
        var second = first with { Number = store.NextPcbNumber(directory), CreatedAt = october, UpdatedAt = october };
        store.SavePcb(newFile, second);
        store.SavePcb(newFile, second with { Number = store.NextPcbNumber(directory) });
        store.SavePcb(oldFile, first with
        {
            UpdatedAt = october, PcbBarcode = "PCB-A", PcbBarcodeResult = AssemblyResult.Ok,
            FasteningResult = AssemblyResult.Ng, InspectionResult = AssemblyResult.Ng,
            ShootingBoltResults = new System.Collections.Generic.Dictionary<Guid, BoltResult>
            {
                [VirtualTestSupport.BoltId(1)] = new(false, 0.75, Error: "Controller error 42")
                {
                    RecordedAt = september,
                    Controller = new("COM10", 1, 21, 876, 3, 1.2, 950, 3156, 19, 3175,
                        9, 42, 0, 6, 87, [21, 876, 3, 120, 75, 950, 3156, 19, 3175, 9, 42, 0, 6, 87])
                    {
                        TorqueCompensationPercent = 95,
                    },
                },
            },
            PickupBoltResults = new System.Collections.Generic.Dictionary<Guid, BoltResult> { [VirtualTestSupport.BoltId(2)] = new(true, 1.2) },
        });

        var reopened = new MachineStore(store.DatabaseFile);
        var page = reopened.LoadPcbs(directory, count: 2);
        Assert.Equal(new long[] { 3, 2 }, page.Select(record => record.Number));
        var saved = Assert.Single(reopened.LoadPcbs(directory, page[^1].Number, count: 2));
        Assert.Equal(1, saved.Number);
        Assert.Equal(september, saved.CreatedAt);
        Assert.Equal(october, saved.UpdatedAt);
        Assert.Equal("PCB-A", saved.PcbBarcode);
        Assert.Equal(AssemblyResult.Ng, saved.Result);
        Assert.Equal("Controller error 42", saved.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Error);
        Assert.Equal(september, saved.ShootingBoltResults[VirtualTestSupport.BoltId(1)].RecordedAt);
        Assert.Equal(19, saved.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Controller!.Angle2);
        Assert.Equal((ushort)95, saved.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Controller!.TorqueCompensationPercent);
        Assert.Equal(0.7125, saved.ShootingBoltResults[VirtualTestSupport.BoltId(1)].CompensatedTorque);
        Assert.Equal(new ushort[] { 21, 876, 3, 120, 75, 950, 3156, 19, 3175, 9, 42, 0, 6, 87 },
            saved.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Controller!.Registers);
        Assert.Equal(1.2, saved.PickupBoltResults[VirtualTestSupport.BoltId(2)].Torque);
        Assert.Equal(2, Directory.GetFiles(directory, "*.db").Length);
        Assert.Equal(4, reopened.NextPcbNumber(directory));
    }

    [Fact]
    public async Task ResultsLoadAllMonthsAndKeepFilteredSelectionWhenRefreshed()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var store = services.GetRequiredService<MachineStore>();
        var results = services.GetRequiredService<ResultsViewModel>();
        results.HistoryDirectory = store.DatabaseFile + ".results";
        var september = new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.FromHours(9));
        for (var number = 1; number <= 130; number++)
        {
            var createdAt = number <= 65 ? september : september.AddDays(1);
            var record = new PcbRecord(number, createdAt, createdAt, "Default", HeatSinkSlot.HeatSink1,
                $"PCB-{number:000}", AssemblyResult.Ok, AssemblyResult.Ok, AssemblyResult.Ok,
                new Dictionary<Guid, BoltResult>(), new Dictionary<Guid, BoltResult>(), []);
            store.SavePcb(Path.Combine(results.HistoryDirectory, $"PCB-{createdAt:yyyy-MM}.db"), record);
        }

        await results.RefreshHistoryCommand.ExecuteAsync(null);
        Assert.Null(results.Error);
        Assert.Equal(Enumerable.Range(1, 130).Reverse().Select(number => (long)number),
            results.Records.Select(record => record.Number));
        results.HistorySearch = "pcb-001";
        results.HistoryDate = september.LocalDateTime.Date;
        results.HistoryResult = AssemblyResult.Ok;
        results.SelectedRecord = Assert.Single(results.Records, results.IsRecordVisible);
        Assert.Equal(1, results.SelectedRecord.Number);

        await results.RefreshHistoryCommand.ExecuteAsync(null);
        Assert.Null(results.Error);
        Assert.Equal(130, results.Records.Count);
        Assert.Same(Assert.Single(results.Records, results.IsRecordVisible), results.SelectedRecord);
        Assert.Equal(1, results.SelectedRecord!.Number);

        var context = new VirtualTestSupport.PausedSynchronizationContext();
        var previous = SynchronizationContext.Current;
        Task refresh;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            refresh = results.RefreshHistoryCommand.ExecuteAsync(null);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        try
        {
            Assert.True(await VirtualTestSupport.WaitUntilAsync(() => context.HasPending, TimeSpan.FromSeconds(2)));
            Assert.Equal(130, results.Records.Count);
            results.HistorySearch = " pcb-002 ";
            results.SelectedRecord = Assert.Single(results.Records, results.IsRecordVisible);
            context.Release();
            await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(2, results.SelectedRecord!.Number);
            Assert.Same(Assert.Single(results.Records, results.IsRecordVisible), results.SelectedRecord);
        }
        finally
        {
            context.Release();
            await refresh.WaitAsync(TimeSpan.FromSeconds(2));
        }

        var selected = results.SelectedRecord;
        File.WriteAllText(Path.Combine(results.HistoryDirectory, "PCB-2026-11.db"), "invalid database");
        await results.RefreshHistoryCommand.ExecuteAsync(null);
        Assert.NotNull(results.Error);
        Assert.Equal(130, results.Records.Count);
        Assert.Same(selected, results.SelectedRecord);
        await results.ShutdownAsync();
    }

    [Fact]
    public void RestoredCounterCannotReuseSavedPcbNumbersOrOverwriteTheirResults()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var directory = store.DatabaseFile + ".results";
        var september = new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.FromHours(9));
        var october = september.AddDays(1);
        var record = new PcbRecord(207, september, september, "Default", HeatSinkSlot.HeatSink1,
            null, AssemblyResult.Pending, AssemblyResult.Pending, AssemblyResult.Pending,
            new Dictionary<Guid, BoltResult>(), new Dictionary<Guid, BoltResult>(), []);
        store.SavePcb(Path.Combine(directory, "PCB-2026-09.db"), record);
        var file = Path.Combine(directory, "PCB-2026-10.db");
        var existing = record with { Number = 203, CreatedAt = october, UpdatedAt = october };
        store.SavePcb(file, existing);
        store.SavePcbImage(file, existing.Number, new(null, october, new(0, 0, 1, 1), true,
            "ORIGINAL", [1, 2, 3]));

        // The settings counter is still zero. All retained months must be considered.
        Assert.Equal(208, store.NextPcbNumber(directory));
        Assert.Equal(209, new MachineStore(store.DatabaseFile).NextPcbNumber(directory));
        Assert.Throws<InvalidDataException>(() => store.SavePcb(file,
            existing with { CreatedAt = october.AddMinutes(8), PcbBarcode = "DIFFERENT" }));

        var saved = store.LoadPcbs(directory).Single(item => item.Number == 203);
        Assert.Equal(october, saved.CreatedAt);
        Assert.Null(saved.PcbBarcode);
        Assert.Equal("ORIGINAL", Assert.Single(store.LoadPcbImages(saved)).Barcode);
    }

    [Fact]
    public void CounterRechecksChangedFoldersAndRetriesFailedReconciliation()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var directory = store.DatabaseFile + ".results";
        var otherDirectory = directory + ".other";
        var timestamp = DateTimeOffset.Now;
        var record = new PcbRecord(207, timestamp, timestamp, "Default", HeatSinkSlot.HeatSink1,
            null, AssemblyResult.Pending, AssemblyResult.Pending, AssemblyResult.Pending,
            new Dictionary<Guid, BoltResult>(), new Dictionary<Guid, BoltResult>(), []);
        store.SavePcb(Path.Combine(directory, "PCB-2026-09.db"), record);
        Assert.Equal(208, store.NextPcbNumber(directory));

        // An incomplete archive must not be opened again for every PCB in this session.
        var incomplete = Path.Combine(directory, "PCB-2026-08.db");
        File.WriteAllBytes(incomplete, []);
        Assert.Equal(209, store.NextPcbNumber(directory + Path.DirectorySeparatorChar));

        store.SavePcb(Path.Combine(otherDirectory, "PCB-2026-10.db"), record with { Number = 400 });
        Assert.Equal(401, store.NextPcbNumber(otherDirectory));
        Assert.Throws<SqliteException>(() => store.NextPcbNumber(directory));
        Assert.Throws<SqliteException>(() => store.NextPcbNumber(directory));
        store.SavePcb(incomplete, record with { Number = 500 });
        Assert.Equal(501, store.NextPcbNumber(directory));
    }

    [Fact]
    public async Task InspectionPanelsJoinOnlyTheMeasuredPcbEvenWhenHistorySavingFails()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = store.DatabaseFile + ".results";
        File.WriteAllText(settings.PcbHistory.Directory, "A file blocks creation of the results folder.");
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var fastening = services.GetRequiredService<BoltFasteningStation>().Station;
        var inspection = services.GetRequiredService<InspectionStation>().Station;
        var layout = services.GetRequiredService<RecipeManager>().Current.Pcb;
        var ipm = new BoltPoint { Name = "IPM 1", Head = FasteningHead.Pickup, MaximumTorque = 7 };
        var pcb = new BoltPoint { Name = "PCB 1" };
        var other = new BoltPoint { Name = "PCB 1", HeatSink = HeatSinkSlot.HeatSink2 };
        layout.BoltPoints = [pcb, other, ipm];
        settings.BoltFastening.FirstFasteningHead = FasteningHead.Pickup;
        settings.BoltFastening.PickupFinalResultOnly = true;
        var first = fastening.GetAssembly(HeatSinkSlot.HeatSink1);
        var controller = new BoltControllerData("COM9", 1, 1, 250, 1, 8, 200, 0, 0, 360, 1, 0, 0, 0, 0, null)
        {
            TorqueCompensationPercent = 80,
        };
        first.RecordBolt(ipm.Head, ipm.Id, new(true, 10)
        {
            Stage = BoltFasteningStage.Final, Controller = controller,
            PreliminaryResult = new(false, 2)
            {
                Stage = BoltFasteningStage.Preliminary, Controller = controller, IsPreliminaryNgExcluded = true,
            },
        });
        first.RecordBolt(pcb.Head, pcb.Id, new(true, null, BoltResultSource.Manual));
        var view = services.GetRequiredService<OperationViewModel>();
        try
        {
            view.Deactivate();
            fastening.TransferAssembliesTo(inspection, fastening.CurrentJob, inspection.CurrentJob);
            var second = inspection.GetAssembly(other.HeatSink);
            var firstPanel = view.InspectionPanels[0];
            var secondPanel = view.InspectionPanels[1];
            var now = DateTimeOffset.Now;
            first.PcbBarcode = "PCB-A";
            first.RecordHeightReference(new(now, new(0, 0, 10), new(1, 0, 10), new(0, 1, 10)));
            first.RecordHeight(pcb.Id, new(now, new(1, 2, 11.5), 10, 1, 1.2));
            Assert.Null(firstPanel.Barcode);
            Assert.Empty(firstPanel.Bolts);
            first.RecordHeight(ipm.Id, new(now, new(3, 4, 11), 10, 1, 1.2));
            Assert.Equal("PCB-A", firstPanel.Barcode);
            Assert.Collection(firstPanel.Bolts,
                row => Assert.Equal(("IPM 1", "8", "OK", 1d, "OK"),
                    (row.Name, row.Torque.Text, row.FasteningVerdict, row.Height, row.HeightVerdict)),
                row => Assert.Equal(("PCB 1", (string?)null, UiText.Get("Manual"), 1.5, "NG"),
                    (row.Name, row.Torque.Text, row.FasteningVerdict, row.Height, row.HeightVerdict)));
            Assert.False(firstPanel.Bolts[0].Torque.ShowMaximum);
            settings.BoltFastening.AcceptTorqueError335AtOrAboveTarget = true;
            Assert.True(firstPanel.Bolts[0].Torque.ShowMaximum);
            Assert.Equal($">{7:0.00}", firstPanel.Bolts[0].Torque.Text);
            ipm.MaximumTorque = 8;
            Assert.Equal("8", firstPanel.Bolts[0].Torque.Text);
            ipm.MaximumTorque = 7;
            settings.BoltFastening.AcceptTorqueError335AtOrAboveTarget = false;
            Assert.Equal("8", firstPanel.Bolts[0].Torque.Text);
            Assert.Empty(secondPanel.Bolts);
            second.IsDataMatrixNgExcluded = true;
            second.PcbBarcode = null;
            second.RecordHeightReference(first.HeightReference!);
            second.RecordHeight(other.Id, new(now, new(4, 5, 10.5), 10, 0, 1));
            Assert.Equal(UiText.Get(AssemblyResult.Pending), secondPanel.Status);
            first.CompleteInspection();
            second.CompleteInspection();
            Assert.Equal("NG", firstPanel.Status);
            Assert.Equal("OK", secondPanel.Status);
            Assert.Equal(UiText.Get("Not read"), secondPanel.Barcode);
            Assert.Null(Assert.Single(secondPanel.Bolts).Torque.Text);
            first.ClearInspectionResults();
            Assert.Null(firstPanel.Barcode);
            Assert.Empty(firstPanel.Bolts);
            Assert.Single(secondPanel.Bolts);
            await history.FlushAsync();
            Assert.NotNull(history.SaveError);
        }
        finally
        {
            File.Delete(settings.PcbHistory.Directory);
            await view.ShutdownAsync();
        }
    }

    [Fact]
    public async Task PcbIdentityAndLiveDetailsFollowResultsAcrossStations()
    {
        var store = VirtualTestSupport.OpenMachineStore();
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = Path.Combine(Path.GetTempPath(), $"PCB-flow-{Guid.NewGuid():N}");
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var view = services.GetRequiredService<OperationViewModel>(); // Also constructs the machine/history subscription.
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var placement = services.GetRequiredService<PcbPlacer>().Station;
        var fastening = services.GetRequiredService<BoltFasteningStation>().Station;
        var inspection = services.GetRequiredService<InspectionStation>();
        var recipe = services.GetRequiredService<RecipeManager>().Current;
        recipe.Pcb.BoltPoints = [new() { Id = VirtualTestSupport.BoltId(1) }, new() { Id = VirtualTestSupport.BoltId(2) }];
        var first = placement.GetAssembly(HeatSinkSlot.HeatSink1);
        var second = placement.GetAssembly(HeatSinkSlot.HeatSink2);
        placement.TransferAssembliesTo(fastening, placement.CurrentJob, fastening.CurrentJob);
        var third = placement.GetAssembly(HeatSinkSlot.HeatSink1);
        await history.FlushAsync();
        Assert.Equal(new long[] { 3, 2, 1 }, view.PcbRecords.Select(record => record.Number));
        Assert.Same(first, fastening.GetAssembly(HeatSinkSlot.HeatSink1));
        view.PcbDetails.Record = view.PcbRecords.Single(record => record.Number == first.PcbNumber);
        recipe.Pcb.BoltPoints.Move(0, 1);
        first.RecordBolt(FasteningHead.Shooting, VirtualTestSupport.BoltId(1), new(false, 0.5, Error: "NG torque"));
        first.RecordBolt(FasteningHead.Pickup, VirtualTestSupport.BoltId(2), new(true, 1.1));
        first.CompleteFastening();
        fastening.TransferAssembliesTo(inspection.Station, fastening.CurrentJob, inspection.Station.CurrentJob);
        Assert.Same(first, inspection.Station.GetAssembly(HeatSinkSlot.HeatSink1));
        Assert.Same(second, inspection.Station.GetAssembly(HeatSinkSlot.HeatSink2));
        first.PcbBarcode = null;
        first.RecordInspectionCapture(new(VirtualTestSupport.BoltId(1), DateTimeOffset.Now,
            new ImageFrame(2, 1, 6, [0, 0, 255, 0, 255, 0]), new PixelRegion(0, 0, 1, 1), null));
        first.CompleteInspection();
        await history.FlushAsync();
        Assert.Equal(first.PcbNumber, view.PcbDetails.Record!.Number);
        Assert.Equal(AssemblyResult.Ng, view.PcbDetails.Record.PcbBarcodeResult);
        Assert.Equal("NG torque", view.PcbDetails.Record.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Error);
        Assert.Equal(1.1, view.PcbDetails.Record.PickupBoltResults[VirtualTestSupport.BoltId(2)].Torque);
        await view.LoadOlderPcbsCommand.ExecuteAsync(null);
        Assert.Equal(3, view.PcbRecords.Count);
        Assert.Null(view.PcbHistoryError);
        await view.PcbDetails.LoadImagesCommand.ExecuteAsync(null);
        var image = Assert.Single(view.PcbDetails.Images);
        Assert.Equal(VirtualTestSupport.BoltId(1), image.Record.BoltId);
        Assert.Equal(1, image.Ordinal);
        Assert.Equal(new[] { VirtualTestSupport.BoltId(1), VirtualTestSupport.BoltId(2) }, view.PcbDetails.Record!.BoltIds);
        Assert.Equal(2, recipe.Pcb.GetBoltOrdinal(VirtualTestSupport.BoltId(1)));
        Assert.NotNull(image.Image);
        Assert.Equal(2, image.Image.PixelWidth);
        Assert.Null(image.Record.Success);
        Assert.Null(image.Verdict);
        Assert.Null(image.Region);
        view.PcbDetails.SelectedBolt = view.PcbDetails.BoltResults.Single(bolt => bolt.BoltId == VirtualTestSupport.BoltId(2));
        Assert.Null(view.PcbDetails.SelectedImage);
        await view.PcbDetails.LoadImagesCommand.ExecuteAsync(null);
        Assert.Null(view.PcbDetails.SelectedImage);
        view.PcbDetails.SelectedBolt = view.PcbDetails.BoltResults.Single(bolt => bolt.BoltId == VirtualTestSupport.BoltId(1));
        Assert.Equal(VirtualTestSupport.BoltId(1), view.PcbDetails.SelectedImage!.Record.BoltId);
        Assert.Equal(3, store.LoadPcbs(settings.PcbHistory.Directory).Count);

        var originalFolder = settings.PcbHistory.Directory;
        var paused = new VirtualTestSupport.PausedSynchronizationContext();
        var previous = SynchronizationContext.Current;
        Task previousLoad;
        try
        {
            SynchronizationContext.SetSynchronizationContext(paused);
            previousLoad = view.LoadOlderPcbsCommand.ExecuteAsync(null);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        try
        {
            Assert.True(await VirtualTestSupport.WaitUntilAsync(() => paused.HasPending, TimeSpan.FromSeconds(2)));
            settings.PcbHistory.Directory = Path.Combine(originalFolder, "new folder");
            view.Activate();
            Assert.NotSame(previousLoad, view.LoadOlderPcbsCommand.ExecutionTask);
            await view.LoadOlderPcbsCommand.ExecutionTask!;
        }
        finally
        {
            paused.Release();
            await previousLoad.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Empty(view.PcbRecords);
        third.PcbBarcode = "Still in original file";
        await history.FlushAsync();
        Assert.Equal("Still in original file", store.LoadPcbs(originalFolder)[0].PcbBarcode);
        Assert.Empty(view.PcbRecords);
        Assert.False(Directory.Exists(settings.PcbHistory.Directory));
        var fourth = placement.GetAssembly(HeatSinkSlot.HeatSink2);
        await history.FlushAsync();
        Assert.Equal(4, fourth.PcbNumber);
        Assert.Equal(4, Assert.Single(store.LoadPcbs(settings.PcbHistory.Directory)).Number);
        Assert.Equal(4, Assert.Single(view.PcbRecords).Number);
        view.PcbDetails.Record = null;
        Assert.Empty(view.PcbDetails.Images);
        await view.ShutdownAsync();

        settings.PcbHistory.Directory = originalFolder;
        await using var restarted = new ServiceCollection().AddSingleton(new MachineStore(store.DatabaseFile))
            .AddVirtualApplication(settings).BuildServiceProvider();
        var reopenedView = restarted.GetRequiredService<OperationViewModel>();
        await reopenedView.LoadOlderPcbsCommand.ExecuteAsync(null);
        Assert.Equal(new long[] { 3, 2, 1 }, reopenedView.PcbRecords.Select(record => record.Number));
        Assert.Empty(restarted.GetRequiredService<PcbPlacer>().Station.Assemblies);
        reopenedView.PcbDetails.Record = reopenedView.PcbRecords[^1];
        Assert.Equal("NG torque", reopenedView.PcbDetails.Record.ShootingBoltResults[VirtualTestSupport.BoltId(1)].Error);
        await reopenedView.PcbDetails.LoadImagesCommand.ExecuteAsync(null);
        Assert.Single(reopenedView.PcbDetails.Images);
        Assert.Empty(store.LoadPcbImages(reopenedView.PcbRecords[1]));
        await reopenedView.ShutdownAsync();
    }

    [Fact]
    public async Task RestartKeepsPcbNumberAndRecordedResults()
    {
        var settings = new MachineSettings();
        settings.PcbHistory.Directory = Path.Combine(Path.GetTempPath(), $"PCB-restart-{Guid.NewGuid():N}");
        var store = VirtualTestSupport.OpenMachineStore();
        await using var services = new ServiceCollection().AddSingleton(store)
            .AddVirtualApplication(settings).BuildServiceProvider();
        var history = services.GetRequiredService<PcbHistoryWriter>();
        var work = services.GetRequiredService<BoltFasteningStation>().Station;
        services.GetRequiredService<VirtualIoService>().SetInput(InputIo.BoltFasteningHeatSink1Present, true);
        var first = work.GetAssembly(HeatSinkSlot.HeatSink1);
        first.RecordBolt(FasteningHead.Shooting, VirtualTestSupport.BoltId(1), new(false, null, Error: "Timeout"));
        work.Restart(work.CurrentJob);
        Assert.Same(first, work.GetAssembly(HeatSinkSlot.HeatSink1));
        work.Complete(work.CurrentJob);
        await history.FlushAsync();
        Assert.Equal("Timeout", Assert.Single(store.LoadPcbs(settings.PcbHistory.Directory)).ShootingBoltResults[VirtualTestSupport.BoltId(1)].Error);
    }

    [Fact]
    public async Task SelectingPickupResultKeepsItsHeadWhenTheImageAlsoHasAShootingResult()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var store = services.GetRequiredService<MachineStore>();
        var details = services.GetRequiredService<PcbResultsViewModel>();
        var bolt = VirtualTestSupport.BoltId(1);
        var result = new BoltResult(true, 5);
        var record = new PcbRecord(1, DateTimeOffset.Now, DateTimeOffset.Now, "Default", HeatSinkSlot.HeatSink1,
            null, AssemblyResult.Ok, AssemblyResult.Ok, AssemblyResult.Ok,
            new Dictionary<Guid, BoltResult> { [bolt] = result },
            new Dictionary<Guid, BoltResult> { [bolt] = result with { Torque = 6 } },
            [bolt])
        {
            DatabaseFile = Path.Combine(store.DatabaseFile + ".results", "PCB-2026-10.db"),
        };
        using var stream = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(
            InspectionPreviewViewModel.CreateBitmap(new ImageFrame(2, 2, 6, new byte[12])), null, null, null));
        encoder.Save(stream);
        store.SavePcb(record.DatabaseFile, record);
        foreach (var imageBolt in new Guid?[] { null, bolt })
            store.SavePcbImage(record.DatabaseFile, record.Number,
                new(imageBolt, record.CreatedAt, new(0, 0, 1, 1), true, null, stream.ToArray()));
        details.Record = record;
        await details.LoadImagesCommand.ExecutionTask!;
        details.SelectedImage = details.Images.Single(image => image.Record.BoltId is null);
        var pickup = details.BoltResults.Single(row => row.Head == FasteningHead.Pickup);
        details.SelectedBolt = pickup;
        Assert.Same(pickup, details.SelectedBolt);
        Assert.Same(Assert.Single(details.BoltStages), details.SelectedBoltStage);
        Assert.Equal(bolt, details.SelectedImage?.Record.BoltId);

        await details.LoadImagesCommand.ExecuteAsync(null);
        Assert.Same(pickup, details.SelectedBolt);
        Assert.Equal(6, details.SelectedBoltStage?.Result.Torque);
    }

    [Fact]
    public async Task OperationShutdownWaitsForPendingResultImagesAndStopsLaterReloads()
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var store = services.GetRequiredService<MachineStore>();
        var details = services.GetRequiredService<PcbResultsViewModel>();
        var operation = services.GetRequiredService<OperationViewModel>();
        var record = new PcbRecord(1, DateTimeOffset.Now, DateTimeOffset.Now, "Default", HeatSinkSlot.HeatSink1,
            null, AssemblyResult.Pending, AssemblyResult.Pending, AssemblyResult.Pending,
            new Dictionary<Guid, BoltResult>(), new Dictionary<Guid, BoltResult>(), [])
        {
            DatabaseFile = Path.Combine(store.DatabaseFile + ".results", "PCB-2026-10.db"),
        };
        store.SavePcb(record.DatabaseFile, record);
        var paused = new VirtualTestSupport.PausedSynchronizationContext();
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(paused);
            details.Record = record;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        var pending = details.LoadImagesCommand.ExecutionTask!;
        Task? shutdown = null;
        try
        {
            Assert.True(await VirtualTestSupport.WaitUntilAsync(() => paused.HasPending, TimeSpan.FromSeconds(2)));
            var next = record with { Number = 2 };
            store.SavePcb(next.DatabaseFile!, next);
            details.Record = next;
            var replacement = details.LoadImagesCommand.ExecutionTask!;
            details.Record = null; // Closing the result window clears its selection.
            var cleared = details.LoadImagesCommand.ExecutionTask!;
            shutdown = operation.ShutdownAsync();
            Assert.False(shutdown.IsCompleted);
            paused.Release();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(pending.IsCompleted);
            Assert.True(replacement.IsCompleted);
            Assert.True(cleared.IsCompleted);
            Assert.Empty(details.Images);
            details.Record = record with { Number = 3 };
            Assert.Same(cleared, details.LoadImagesCommand.ExecutionTask);
            Assert.Null(details.ImageError);
        }
        finally
        {
            paused.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
            if (shutdown is not null)
                await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PcbSelectionDiscardsPreviousImageLoadAndItsError(bool corruptImage, bool earlierPcbImage)
    {
        await using var services = MachineTestSupport.CreateDiagnosticServices();
        var store = services.GetRequiredService<MachineStore>();
        var details = services.GetRequiredService<PcbResultsViewModel>();
        var record = new PcbRecord(1, DateTimeOffset.Now, DateTimeOffset.Now, "Default", HeatSinkSlot.HeatSink1,
            null, AssemblyResult.Pending, AssemblyResult.Pending, AssemblyResult.Pending,
            new Dictionary<Guid, BoltResult>(), new Dictionary<Guid, BoltResult>(), [])
        {
            DatabaseFile = Path.Combine(store.DatabaseFile + ".results", "PCB-2026-09.db"),
        };
        using var stream = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(
            InspectionPreviewViewModel.CreateBitmap(new ImageFrame(2, 2, 6, new byte[12])), null, null, null));
        encoder.Save(stream);
        store.SavePcb(record.DatabaseFile, record);
        store.SavePcbImage(record.DatabaseFile, record.Number,
            new(null, earlierPcbImage ? record.CreatedAt.AddMinutes(-8) : record.CreatedAt,
                new(0, 0, 1, 1), true, "PCB-1",
                corruptImage ? [1, 2, 3] : stream.ToArray()));
        store.SavePcbImage(record.DatabaseFile, record.Number,
            new(VirtualTestSupport.BoltId(1), record.CreatedAt, new(0, 0, 1, 1), true, null, stream.ToArray()));
        var next = record with { Number = 2 };
        store.SavePcb(next.DatabaseFile!, next);

        var context = new VirtualTestSupport.PausedSynchronizationContext();
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            details.Record = record;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        var pending = details.LoadImagesCommand.ExecutionTask!;
        try
        {
            Assert.True(await VirtualTestSupport.WaitUntilAsync(() => context.HasPending, TimeSpan.FromSeconds(2)));
            details.Record = next;
            context.Release();
            await details.LoadImagesCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(2));
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Same(next, details.Record);
            Assert.Empty(details.Images);
            Assert.Null(details.SelectedImage);
            Assert.Null(details.ImageError);

            details.Record = record;
            await details.LoadImagesCommand.ExecutionTask!;
            Assert.Equal(2, details.Images.Count);
            Assert.NotNull(details.Images.Single(image => image.Record.BoltId is not null).Image);
            var barcodeImage = details.Images.Single(image => image.Record.BoltId is null);
            if (corruptImage || earlierPcbImage)
            {
                Assert.NotNull(details.ImageError);
                Assert.Null(barcodeImage.Image);
                Assert.NotNull(barcodeImage.Error);
                Assert.Equal("—", barcodeImage.Verdict);
                Assert.Equal(barcodeImage.Error, barcodeImage.Details);
            }
            else
            {
                Assert.Null(details.ImageError);
                Assert.Equal("PCB-1", barcodeImage.Record.Barcode);
                Assert.NotNull(barcodeImage.Image);
            }
        }
        finally
        {
            context.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }
}
