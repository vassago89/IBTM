using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IBTM.BoltFastening;
using IBTM.Core;
using IBTM.Device;
using IBTM.Hantas;
using IBTM.Inspection;
using IBTM.NgConveyor;
using IBTM.PcbSupply;
using IBTM.UI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IBTM.Virtual.Tests.VirtualTestSupport;

namespace IBTM.Virtual.Tests;

public sealed class IoStartupTests
{
    [Fact]
    public async Task StartRequiresRunOutputFeedbackOnlyForEnabledConveyors()
    {
        var settings = new MachineSettings
        {
            Units = MachineTestSupport.EnableOnly(MachineTestSupport.MachineUnit.PickupBoltFeeder),
        };
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var signals = services.GetRequiredService<IoSignals>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        try
        {
            io.SetInput(InputIo.ServoMainContactorOn, true);
            signals.InvalidateOutputs();
            Assert.Null(signals.Outputs[OutputIo.MainConveyorRun].IsOn);
            Assert.Null(signals.Outputs[OutputIo.NgConveyorRun].IsOn);
            Assert.True(state.Available);
            Assert.True(machine.IsStartAllowed, machine.StartBlock.ToString());

            settings.Units.MainConveyor = true;
            Assert.False(state.Available);
            Assert.False(machine.IsStartAllowed);
            settings.Units.MainConveyor = false;
            settings.Units.NgConveyor = true;
            Assert.False(state.Available);
            Assert.False(machine.IsStartAllowed);
            settings.Units.NgConveyor = false;

            // Disabled equipment that is actually running still prevents START.
            io.SetOutput(OutputIo.MainConveyorRun, true);
            signals.RefreshOutputs();
            Assert.False(machine.IsStartAllowed);
            io.SetOutput(OutputIo.MainConveyorRun, false);
            signals.RefreshOutputs();
            Assert.True(machine.IsStartAllowed);
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task NgButtonLampsSkipUnchangedWritesAndCorrectChangedOutputFeedback()
    {
        var feedback = new VirtualIoService(Outputs(new NgConveyorHardwareSettings(), new NgShuttleHardwareSettings()), new());
        var io = new StartupIo(feedback);
        io.Initialize();
        feedback.SetInputs((InputIo.NgShuttleUp, true), (InputIo.NgShuttleDown, false),
            (InputIo.NgConveyorPosition1Occupied, true));
        var conveyor = new NgCarrierConveyor(io, new(), new());
        var writes = 0;
        var reads = 0;
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output is OutputIo.NgCarrierEjectLamp or OutputIo.NgCarrierEjectCompleteLamp)
                Interlocked.Increment(ref writes);
        };
        void ObserveRead(OutputIo output)
        {
            io.BeforeOutputRead = ObserveRead;
            if (output == OutputIo.NgCarrierEjectCompleteLamp)
                Interlocked.Increment(ref reads);
        }
        io.BeforeOutputRead = ObserveRead;
        using var stop = new CancellationTokenSource();
        var run = conveyor.RunAsync(stop.Token);
        try
        {
            Assert.Equal(NgConveyorState.ReadyToEject, conveyor.Step);
            Assert.Equal(1, Volatile.Read(ref writes));
            foreach (var pressed in new[] { true, false, true, false })
            {
                var before = Volatile.Read(ref reads);
                feedback.SetInput(InputIo.NgCarrierEjectCompleteButton, pressed);
                Assert.True(await WaitUntilAsync(() => Volatile.Read(ref reads) > before, TimeSpan.FromSeconds(1)));
            }
            Assert.Equal(1, Volatile.Read(ref writes));

            // External output changes must be corrected; a cached last command is insufficient.
            feedback.SetOutput(OutputIo.NgCarrierEjectLamp, false);
            feedback.SetOutput(OutputIo.NgCarrierEjectCompleteLamp, true);
            feedback.SetInput(InputIo.NgCarrierEjectCompleteButton, true);
            Assert.True(await WaitUntilAsync(() => feedback.GetOutput(OutputIo.NgCarrierEjectLamp)
                && !feedback.GetOutput(OutputIo.NgCarrierEjectCompleteLamp), TimeSpan.FromSeconds(1)));
            Assert.Equal(3, Volatile.Read(ref writes));
            Assert.False(feedback.GetOutput(OutputIo.NgConveyorRun));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
        Assert.False(feedback.GetOutput(OutputIo.NgCarrierEjectLamp));
        Assert.False(feedback.GetOutput(OutputIo.NgCarrierEjectCompleteLamp));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuzzerAcknowledgementFollowsTheAlarmWriteAndPreservesLaterAlarms(bool laterAlarm)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        using var release = new ManualResetEventSlim();
        var writingBuzzer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output != OutputIo.Buzzer || !on)
                return;
            io.BeforeOutputWrite = null;
            writingBuzzer.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(2)));
        };
        var alarming = Task.Run(() => state.SetError(MachineAlarm.BoltFastening));
        try
        {
            await writingBuzzer.Task.WaitAsync(TimeSpan.FromSeconds(2));
            machine.SilenceBuzzer();
            if (laterAlarm)
            {
                state.ClearError();
                state.SetError(MachineAlarm.BoltFastening);
            }
            release.Set();
            await alarming.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(laterAlarm, io.GetOutput(OutputIo.Buzzer));
            Assert.True(io.GetOutput(OutputIo.TowerLampRed));
        }
        finally
        {
            release.Set();
            await alarming;
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task AlarmIndicatorsAreNotOverwrittenByAnEarlierRunNotification()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        using var release = new ManualResetEventSlim();
        var writingRunLamp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output != OutputIo.TowerLampGreen || !on)
                return;
            io.BeforeOutputWrite = null;
            writingRunLamp.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(2)));
        };
        var running = Task.Run(() => state.AutomaticRunning = true);
        try
        {
            await writingRunLamp.Task.WaitAsync(TimeSpan.FromSeconds(2));
            state.SetError(MachineAlarm.BoltFastening);
            release.Set();
            await running.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(MachineAlarm.BoltFastening, state.Alarm);
            Assert.True(io.GetOutput(OutputIo.TowerLampRed));
            Assert.False(io.GetOutput(OutputIo.TowerLampGreen));
            Assert.False(io.GetOutput(OutputIo.TowerLampYellow));
            Assert.True(io.GetOutput(OutputIo.Buzzer));
        }
        finally
        {
            release.Set();
            await running;
            io.BeforeOutputWrite = null;
            state.AutomaticRunning = false;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task IndicatorWriteFailureDoesNotBlockLaterAlarmNotification()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        try
        {
            io.BeforeOutputWrite = (output, on) =>
            {
                if (output == OutputIo.TowerLampGreen && on)
                    throw new IOException("Run lamp write failed.");
            };
            state.AutomaticRunning = true;
            io.BeforeOutputWrite = null;

            state.SetError(MachineAlarm.Inspection);

            Assert.True(io.GetOutput(OutputIo.TowerLampRed));
            Assert.False(io.GetOutput(OutputIo.TowerLampGreen));
            Assert.False(io.GetOutput(OutputIo.TowerLampYellow));
            Assert.True(io.GetOutput(OutputIo.Buzzer));
        }
        finally
        {
            io.BeforeOutputWrite = null;
            state.AutomaticRunning = false;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task ReleasingReverseDuringReadyCheckDoesNotPulseMotorStart()
    {
        var virtualIo = new VirtualIoService(VirtualTestSupport.Outputs(), new());
        var io = new StartupIo(virtualIo);
        io.Initialize();
        using var bus = new AdcControllerStub();
        bus.BindIo(virtualIo, FasteningHead.Pickup);
        var head = new AdcBoltHead(bus, io, FasteningHead.Pickup, new(), 1, "Virtual", 115200);
        using var release = new CancellationTokenSource();
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.PickupBoltDirection && on)
                io.BeforeOutputRead = _ => release.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => head.RunReverseAsync(release.Token));

        Assert.Equal(0, bus.StartWrites);
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleResetPulsesBothHeadsWithoutReinitializingTheMachine(bool controllerAlarm)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        var pickup = services.GetRequiredKeyedService<IBoltHead>(FasteningHead.Pickup);
        services.GetRequiredService<VirtualIoService>().SetInput(InputIo.ServoMainContactorOn, true);
        await machine.InitializeAsync();
        try
        {
            await WaitUntilAsync(() => state.ServoPowerOn && !state.FeedbackReadiness.Faulted);
            if (controllerAlarm)
            {
                var bus = (VirtualAdcBus)services.GetRequiredKeyedService<IAdcBus>(FasteningHead.Pickup);
                var slave = services.GetRequiredService<MachineSettings>().Hantas.PickupSlaveAddress;
                await pickup.SelectPresetAsync(1);
                bus.SetNextFasteningResult(slave, AdcEventStatus.Error);
                Assert.False((await pickup.TightenAsync()).Success);
                await Assert.ThrowsAsync<InvalidOperationException>(() => pickup.CheckReadyAsync());
            }

            Assert.Equal(MachineAlarm.None, state.Alarm);
            Assert.True(machine.IsResetAllowed);
            var initializations = io.Initializations;
            var resets = new List<(OutputIo, bool)>();
            io.BeforeOutputWrite = (output, on) =>
            {
                if (output is OutputIo.ShootingBoltReset or OutputIo.PickupBoltReset)
                    resets.Add((output, on));
            };

            await machine.ResetAsync();

            Assert.Equal(new[]
            {
                (OutputIo.ShootingBoltReset, true), (OutputIo.ShootingBoltReset, false),
                (OutputIo.PickupBoltReset, true), (OutputIo.PickupBoltReset, false),
            }, resets);
            Assert.Equal(initializations, io.Initializations);
            Assert.Equal(MachineAlarm.None, state.Alarm);
            await pickup.CheckReadyAsync();
        }
        finally
        {
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task StopDuringResetAdmissionPreventsHardwareInitialization()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        var initializations = io.Initializations;
        state.SetError(MachineAlarm.Inspection);
        io.BeforeOutputRead = _ => machine.Stop();
        try
        {
            await machine.ResetAsync();

            Assert.Equal(initializations, io.Initializations);
            Assert.Equal(MachineAlarm.Inspection, state.Alarm);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            io.BeforeOutputRead = null;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HardwareAndScreenResetIgnoreRepeatedRequestsAndRecheckLiveRunOutput(bool outputStillOn)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var operations = services.GetRequiredService<OperationCancellation>();
        var io = services.GetRequiredService<StartupIo>();
        var inputs = services.GetRequiredService<VirtualIoService>();
        var resetCommand = services.GetRequiredService<OperationViewModel>().ResetCommand;
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        var initializations = io.Initializations;
        using var owner = operations.TryBegin();
        Assert.NotNull(owner);
        state.AutomaticRunning = true;
        state.SetError(MachineAlarm.MainConveyor);
        owner.Cancel();
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgements = 0;
        var headResets = 0;
        io.BeforeOutputWrite = (output, on) =>
        {
            if (on && output is OutputIo.ShootingBoltReset or OutputIo.PickupBoltReset)
                Interlocked.Increment(ref headResets);
            if (output == OutputIo.Buzzer && !on)
            {
                Interlocked.Increment(ref acknowledgements);
                acknowledged.TrySetResult();
            }
        };
        var resetStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resetCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnResetChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(MachineController.IsResetting))
                return;
            if (machine.IsResetting)
                resetStarted.TrySetResult();
            else
                resetCompleted.TrySetResult();
        }

        machine.PropertyChanged += OnResetChanged;
        inputs.SetInput(InputIo.ResetButton, true);
        try
        {
            await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await resetStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(machine.IsResetting);
            Assert.Equal(initializations, io.Initializations);
            Assert.Equal(MachineAlarm.MainConveyor, state.Alarm);
            io.SetOutput(OutputIo.Buzzer, true);
            inputs.SetInput(InputIo.ResetButton, false);
            inputs.SetInput(InputIo.ResetButton, true);
            var repeatedClick = resetCommand.ExecuteAsync(null);
            await repeatedClick.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(machine.IsResetting);
            Assert.True(io.GetOutput(OutputIo.Buzzer));
            Assert.Equal(1, Volatile.Read(ref acknowledgements));
            io.SetOutput(OutputIo.MainConveyorRun, outputStillOn);
            state.AutomaticRunning = false;
            owner.Dispose();
            await resetCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(machine.IsResetting);
            Assert.Equal(outputStillOn ? MachineAlarm.MainConveyor : MachineAlarm.None, state.Alarm);
            Assert.Equal(initializations + (outputStillOn ? 0 : 1), io.Initializations);
            Assert.Equal(outputStillOn ? 0 : 2, headResets);
            Assert.Equal(outputStillOn, io.GetOutput(OutputIo.MainConveyorRun));
        }
        finally
        {
            machine.PropertyChanged -= OnResetChanged;
            inputs.SetInput(InputIo.ResetButton, false);
            owner.Dispose();
            state.AutomaticRunning = false;
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(OutputIo.MainConveyorRun)]
    [InlineData(OutputIo.NgConveyorRun)]
    public async Task ResetRechecksRunOutputsWhenAcquiredFeedbackStillSaysStopped(OutputIo output)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        try
        {
            state.SetError(MachineAlarm.Inspection);
            io.SetOutput(output, true);
            Assert.False(state.IsRunning);
            Assert.True(machine.IsResetAllowed); // The button sees the older acquisition.

            await machine.ResetAsync();

            Assert.Equal(MachineAlarm.Inspection, state.Alarm);
            Assert.True(io.GetOutput(output)); // Initialization would stop/clear this output.
            Assert.False(io.GetOutput(OutputIo.Buzzer)); // Acknowledgement still works.
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task ResetReportsAdmissionInputReadFailure()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        var initializations = io.Initializations;
        var error = new IOException("RESET selector read failed.");
        try
        {
            state.SetError(MachineAlarm.Inspection);
            io.BeforeInputRead = input =>
            {
                if (input != InputIo.AutoMode)
                    return;
                io.BeforeInputRead = null;
                throw error;
            };
            await machine.ResetAsync();
            Assert.Equal(MachineAlarm.IoCommunication, state.Alarm);
            Assert.Contains(error.Message, state.AlarmDetail);
            Assert.Equal(initializations, io.Initializations);

            await machine.ResetAsync();
            Assert.Equal(MachineAlarm.None, state.Alarm);
        }
        finally
        {
            io.BeforeInputRead = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task ResetReportsLiveOutputReadFailureWithoutClearingTheAlarm()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        var error = new IOException("RESET output read failed.");
        try
        {
            state.SetError(MachineAlarm.Inspection);
            io.OutputReadError = error;
            await machine.ResetAsync();
            Assert.Equal(MachineAlarm.IoCommunication, state.Alarm);
            Assert.Contains(error.Message, state.AlarmDetail);

            io.OutputReadError = null;
            await machine.ResetAsync();
            Assert.Equal(MachineAlarm.None, state.Alarm);
        }
        finally
        {
            io.OutputReadError = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task MachineStopClearsBothIoBoltStartsEvenWhenOneWriteFails()
    {
        var settings = new MachineSettings();
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        io.Initialize();
        io.SetOutput(OutputIo.PickupBoltStart, true);
        io.SetOutput(OutputIo.ShootingBoltStart, true);
        var error = new IOException("Pickup START OFF failed.");
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.PickupBoltStart && !on)
                throw error;
        };

        var failure = Assert.Throws<AggregateException>(machine.Stop);
        Assert.Contains(error, failure.Flatten().InnerExceptions);
        Assert.True(io.GetOutput(OutputIo.PickupBoltStart));
        Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
        io.BeforeOutputWrite = null;
        machine.Stop();
        Assert.False(io.GetOutput(OutputIo.PickupBoltStart));
        Assert.False(io.GetOutput(OutputIo.ShootingBoltStart));
    }

    [Fact]
    public async Task IoFasteningStopWriteFailureRequiresANewCycleAfterStopping()
    {
        var settings = new MachineSettings();
        await using var services = CreateServices(settings);
        var io = services.GetRequiredService<StartupIo>();
        var head = Assert.IsType<AdcBoltHead>(services.GetRequiredKeyedService<IBoltHead>(FasteningHead.Pickup));
        io.Initialize();
        await head.SelectPresetAsync(1);
        var stopError = new IOException("START OFF failed after completion.");
        var starts = 0;
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output != OutputIo.PickupBoltStart)
                return;
            if (!on)
                throw stopError;
            starts++;
        };
        var cycle = head.TightenAsync();
        Assert.Same(stopError, await Assert.ThrowsAsync<IOException>(() => cycle));
        io.BeforeOutputWrite = null;
        head.Stop();
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.PickupBoltStart && on)
                starts++;
        };
        var next = head.TightenAsync();
        Assert.False(next.IsCompleted);
        var result = await next;
        Assert.True(result.Success);
        Assert.NotNull(result.Torque);
        Assert.NotNull(result.Controller);
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task FasteningPreservesHeadFailureWhenStopAlsoFails()
    {
        var settings = new MachineSettings();
        await using var services = CreateServices(settings);
        var io = services.GetRequiredService<StartupIo>();
        var head = services.GetRequiredKeyedService<IBoltHead>(FasteningHead.Pickup);
        io.Initialize();
        await head.SelectPresetAsync(1);
        var feedError = new IOException("Head output unavailable.");
        var stopError = new IOException("START OFF failed.");
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.PickupBoltStart && !on)
                throw stopError;
        };
        var failure = await Assert.ThrowsAsync<AggregateException>(() => head.TightenAsync(
            feedAsync: token => throw feedError));
        Assert.Contains(feedError, failure.InnerExceptions);
        Assert.Contains(stopError, failure.InnerExceptions);
        io.BeforeOutputWrite = null;
        ((AdcBoltHead)head).Stop();
    }

    [Fact]
    public async Task TeachingStopsSequenceSmemaButLeavesDirectOutputsAvailable()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        var supply = services.GetRequiredService<PcbSupplier>();
        OutputIo[] smema = [OutputIo.PcbSupplyReadyToFront1,
            OutputIo.MainConveyorReadyToFront2, OutputIo.MainConveyorAvailableToRear];
        io.AutoResponseEnabled = false;
        foreach (var output in smema)
            io.SetOutput(output, true);
        await machine.InitializeAsync();
        try
        {
            Assert.All(smema, output => Assert.False(io.GetOutput(output)));
            io.SetInput(InputIo.AutoMode, false);
            supply.SetUpstreamReady(true);
            Assert.True(io.GetOutput(OutputIo.PcbSupplyReadyToFront1));
            io.SetInputs((InputIo.AutoMode, true));
            Assert.All(smema, output => Assert.False(io.GetOutput(output)));
            supply.SetUpstreamReady(true);
            Assert.False(io.GetOutput(OutputIo.PcbSupplyReadyToFront1));
            foreach (var output in smema)
            {
                io.SetOutput(output, true);
                supply.SetUpstreamReady(false);
                Assert.True(io.GetOutput(output));
                io.SetOutput(output, false);
            }
            io.SetInput(InputIo.AutoMode, false);
            supply.SetUpstreamReady(true);
            Assert.True(io.GetOutput(OutputIo.PcbSupplyReadyToFront1));
        }
        finally
        {
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task TeachingSmemaIgnoresPeerInputsButRequiresSelectorFeedback()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        var supply = services.GetRequiredService<PcbSupplier>();
        var conveyor = services.GetRequiredService<IBTM.Conveyor.MainConveyor>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        services.GetRequiredService<VirtualIoService>().AutoResponseEnabled = false;
        try
        {
            io.BeforeInputRead = input =>
            {
                if (input is InputIo.PcbSupplyAvailableFromFront1
                    or InputIo.MainConveyorAvailableFromFront2
                    or InputIo.MainConveyorReadyFromRear)
                    throw new IOException("Peer SMEMA must not be read in teaching.");
            };
            supply.TestUpstreamCarrierAvailable = true;
            conveyor.TestUpstreamCarrierAvailable = true;
            conveyor.TestDownstreamReady = true;
            Assert.True(supply.UpstreamCarrierAvailable);
            Assert.True(conveyor.UpstreamCarrierAvailable);
            Assert.True(conveyor.DownstreamReady);
            supply.TestUpstreamCarrierAvailable = false;
            conveyor.TestUpstreamCarrierAvailable = false;
            conveyor.TestDownstreamReady = false;
            Assert.False(supply.UpstreamCarrierAvailable);
            Assert.False(conveyor.UpstreamCarrierAvailable);
            Assert.False(conveyor.DownstreamReady);

            io.BeforeInputRead = input =>
            {
                if (input == InputIo.AutoMode)
                    throw new IOException("Selector feedback is unavailable.");
            };
            Assert.Throws<IOException>(() => supply.UpstreamCarrierAvailable);
            Assert.Throws<IOException>(() => conveyor.UpstreamCarrierAvailable);
            Assert.Throws<IOException>(() => conveyor.DownstreamReady);
        }
        finally
        {
            io.BeforeInputRead = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task PhysicalInputWithoutAValidScanIsNotOffOrCompleted()
    {
        // Construction and unavailable reads must not invoke either native SDK.
        using var physical = new PhysicalIoService(
            new IBTM.AlphaMotion.AlphaMotionController(new()),
            new IBTM.Ajin.AjinController(new()),
            new Dictionary<InputIo, int> { [InputIo.PcbPlacementHeatSink1Present] = 54 },
            new Dictionary<OutputIo, OutputHardware>(),
            new());
        IIoService io = physical;

        Assert.Throws<IOException>(() => io.GetInput(InputIo.PcbPlacementHeatSink1Present));
        Assert.Contains("no configured input address", Assert.Throws<IOException>(
            () => io.GetInput(InputIo.PcbPlacementCarrierPresent)).Message);
        await Assert.ThrowsAsync<IOException>(
            () => io.WaitForInputAsync(InputIo.PcbPlacementHeatSink1Present, false));
    }

    [Fact]
    public async Task DiagnosticOutputReportsSafetyReadFailureAndCancelsActiveOperations()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        using var operation = services.GetRequiredService<OperationCancellation>().Link();
        var error = new IOException("Diagnostic selector read failed.");
        try
        {
            io.BeforeInputRead = input =>
            {
                if (input != InputIo.AutoMode)
                    return;
                io.BeforeInputRead = null;
                throw error;
            };

            Assert.Same(error, Assert.Throws<IOException>(
                () => machine.ToggleDiagnosticOutput(OutputIo.ShootBolt)));
            Assert.Equal(MachineAlarm.IoCommunication, state.Alarm);
            Assert.Contains(error.Message, state.AlarmDetail);
            Assert.True(operation.IsCancellationRequested);
            Assert.False(io.GetOutput(OutputIo.ShootBolt));
        }
        finally
        {
            io.BeforeInputRead = null;
            operation.Dispose();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task InputFaultStopsReachableOutputsAndManualStopCanRetry()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        var physicalOutputs = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        try
        {
            io.AllowWritesWhileUnavailable = true;
            machine.ToggleDiagnosticOutput(OutputIo.MainConveyorRun);
            Assert.True(physicalOutputs.GetOutput(OutputIo.MainConveyorRun));

            io.Disconnect(new IOException("Input controller disconnected; motor controller is still connected."));
            Assert.False(io.IsReady);
            Assert.False(physicalOutputs.GetOutput(OutputIo.MainConveyorRun));

            // Drain reads already in flight before checking the manual commands.
            await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
            var readsBeforeManualCommands = io.ReadsWhileUnavailable;

            physicalOutputs.SetOutput(OutputIo.MainConveyorRun, true);
            await machine.StopManualConveyorAsync(OutputIo.MainConveyorRun);
            Assert.False(physicalOutputs.GetOutput(OutputIo.MainConveyorRun));
            Assert.Equal(OutputBlockReason.IoUnavailable, machine.ToggleDiagnosticOutput(OutputIo.MainConveyorRun));
            Assert.Equal(readsBeforeManualCommands, io.ReadsWhileUnavailable);
        }
        finally
        {
            // Teardown can now read feedback; the assertions above exercised the disconnect.
            io.Initialize();
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScreenStopReportsOutputFailureAndStillStopsOtherDevices(bool motionWindow)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        var stop = motionWindow
            ? services.GetRequiredService<MotionDiagnosticsViewModel>().StopCommand
            : services.GetRequiredService<OperationViewModel>().StopCommand;
        io.SetOutput(OutputIo.MainConveyorRun, true);
        io.SetOutput(OutputIo.NgConveyorRun, true);
        var outputError = new IOException("Main conveyor STOP write failed.");
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.MainConveyorRun && !on)
                throw outputError;
        };
        try
        {
            await stop.ExecuteAsync(null);
            Assert.False(io.GetOutput(OutputIo.NgConveyorRun));
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.Equal(MachineAlarm.StopFailed, state.Alarm);
            Assert.Contains(outputError.Message, state.AlarmDetail);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(typeof(ManualHardwareViewModel))]
    [InlineData(typeof(MotionDiagnosticsViewModel))]
    [InlineData(typeof(OperationViewModel))]
    public async Task RepeatedStopSendsOffImmediatelyAndShutdownWaitsForEarlierRequest(Type viewType)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        var view = services.GetRequiredService(viewType);
        var stop = view switch
        {
            ManualHardwareViewModel manual => manual.Conveyors[0].StopCommand,
            MotionDiagnosticsViewModel motion => motion.StopCommand,
            OperationViewModel operation => operation.StopCommand,
            _ => throw new ArgumentOutOfRangeException(nameof(viewType)),
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var outputError = new IOException("Earlier STOP write failed.");
        var attempts = 0;
        io.SetOutput(OutputIo.MainConveyorRun, true);
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output != OutputIo.MainConveyorRun || on
                || Interlocked.Increment(ref attempts) != 1)
                return;
            entered.SetResult();
            // Hold only the first synchronous SDK call; a second STOP must still send OFF.
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Pending STOP was not released.");
            throw outputError;
        };
        var first = stop.ExecuteAsync(null);
        var second = Task.CompletedTask;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            second = stop.ExecuteAsync(null);
            await WaitUntilAsync(() => !io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(first.IsCompleted);
            var shutdown = view switch
            {
                ManualHardwareViewModel manual => manual.ShutdownAsync(),
                MotionDiagnosticsViewModel motion => motion.ShutdownAsync(),
                OperationViewModel operation => operation.ShutdownAsync(),
                _ => throw new ArgumentOutOfRangeException(nameof(viewType)),
            };
            await Task.WhenAny(shutdown, Task.Delay(100));
            Assert.False(shutdown.IsCompleted);

            release.Set();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(first.IsCompleted);
            Assert.True(second.IsCompleted);
            Assert.Contains(outputError.Message, state.AlarmDetail);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            release.Set();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(InputIo.EmergencyStop1Pressed, true, MachineAlarm.EmergencyStop, false)]
    [InlineData(InputIo.AutoMode, false, MachineAlarm.StopFailed, false)]
    [InlineData(InputIo.EmergencyStop1Pressed, true, MachineAlarm.EmergencyStop, true)]
    public async Task InputTriggeredStopFailureKeepsFeedbackAndRecoveryAlive(
        InputIo input,
        bool value,
        MachineAlarm alarm,
        bool manualRun)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        var feedback = services.GetRequiredService<MachineFeedbackMonitor>();
        await machine.InitializeAsync();
        var row = services.GetRequiredService<ManualHardwareViewModel>().Conveyors
            .Single(item => item.Io.Signal == OutputIo.MainConveyorRun);
        var running = manualRun ? row.RunCommand.ExecuteAsync(null) : Task.CompletedTask;
        if (manualRun)
            await WaitUntilAsync(() => io.GetOutput(OutputIo.MainConveyorRun));
        else
            io.SetOutput(OutputIo.MainConveyorRun, true);
        io.SetOutput(OutputIo.NgConveyorRun, true);
        var outputError = new IOException("Main conveyor STOP write failed during input notification.");
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.MainConveyorRun && !on)
                throw outputError;
        };
        try
        {
            io.PendingInput = (input, value);
            await WaitUntilAsync(() => feedback.Failure is not null
                || state.AlarmDetail?.Contains(outputError.Message) == true);
            await running.WaitAsync(TimeSpan.FromSeconds(2));
            if (manualRun)
                await row.StopCommand.ExecuteAsync(null);
            var scans = Volatile.Read(ref io.InputScans);
            await WaitUntilAsync(() => feedback.Failure is not null || Volatile.Read(ref io.InputScans) > scans);
            Assert.Null(feedback.Failure);
            Assert.Equal(alarm, state.Alarm);
            Assert.Contains(outputError.Message, state.AlarmDetail);
            Assert.False(io.GetOutput(OutputIo.NgConveyorRun));
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));

            // The next input scan and explicit recovery must remain usable.
            io.BeforeOutputWrite = null;
            io.PendingInput = (input, !value);
            await WaitUntilAsync(() => io.GetInput(input) == !value);
            machine.Stop();
            await WaitUntilAsync(() => machine.IsResetAllowed);
            Assert.True(machine.IsResetAllowed);
            await machine.ResetAsync();
            Assert.False(state.IsError);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            row.RunCommand.Cancel();
            await running;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task AutomaticStopFailureKeepsFeedbackAliveAndStaysAtCommandBoundary()
    {
        await using var services = CreateServices(new MachineSettings
        {
            Units = new UnitSettings
            {
                PcbSupply = false,
                PcbPlacement = false,
                PickupBoltFeeder = false,
                ShootingBoltFeeder = false,
                BoltFastening = false,
                Inspection = false,
                NgConveyor = false,
            },
        });
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        var feedback = services.GetRequiredService<MachineFeedbackMonitor>();
        services.GetRequiredService<VirtualIoService>().SetInput(InputIo.ServoMainContactorOn, true);
        await machine.InitializeAsync();
        // Physical SMEMA outputs are enabled in automatic mode, not teaching mode.
        services.GetRequiredService<VirtualIoService>().SetInput(InputIo.AutoMode, false);
        await WaitUntilAsync(() => machine.IsStartAllowed);
        var running = Record.ExceptionAsync(() => machine.StartAsync());
        try
        {
            await WaitUntilAsync(() => state.AutomaticRunning && io.GetOutput(OutputIo.MainConveyorReadyToFront2));
            io.SetOutput(OutputIo.MainConveyorRun, true);
            io.SetOutput(OutputIo.NgConveyorRun, true);
            io.BeforeOutputWrite = (output, on) =>
            {
                if (output == OutputIo.MainConveyorRun && !on)
                    throw new IOException("Automatic conveyor STOP failed.");
            };
            io.PendingInput = (InputIo.EmergencyStop1Pressed, true);
            Assert.Null(await running.WaitAsync(TimeSpan.FromSeconds(2)));
            var scans = Volatile.Read(ref io.InputScans);
            await WaitUntilAsync(() => feedback.Failure is not null || Volatile.Read(ref io.InputScans) > scans);
            Assert.Null(feedback.Failure);
            Assert.Equal(MachineAlarm.EmergencyStop, state.Alarm);
            Assert.Contains("Automatic conveyor STOP failed.", state.AlarmDetail);
            Assert.False(io.GetOutput(OutputIo.NgConveyorRun));
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            io.BeforeOutputWrite = null;
            io.PendingInput = (InputIo.EmergencyStop1Pressed, false);
            await WaitUntilAsync(() => !io.GetInput(InputIo.EmergencyStop1Pressed));
        }
        finally
        {
            io.BeforeOutputWrite = null;
            machine.Stop();
            await running;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task ManualFailureStopsRemainingOutputsAndReportsStopFailure()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        var log = services.GetRequiredService<ApplicationLog>();
        await machine.InitializeAsync();
        var operationFailure = new IOException("Manual device command failed.");
        var stopFailure = new IOException("Main conveyor STOP failed.");
        Assert.True(state.SetupEditingEnabled);
        try
        {
            io.SetOutput(OutputIo.MainConveyorRun, true);
            io.SetOutput(OutputIo.NgConveyorRun, true);
            io.BeforeOutputWrite = (output, on) =>
            {
                if (output == OutputIo.MainConveyorRun && !on)
                    throw stopFailure;
            };
            var commandFailure = Record.Exception(() =>
                machine.ReportManualFailure(MachineAlarm.IoCommunication, operationFailure));

            Assert.Null(commandFailure);
            Assert.Equal(MachineAlarm.IoCommunication, state.Alarm);
            Assert.Contains(operationFailure.ToString(), state.AlarmDetail);
            Assert.Contains(log.Snapshot(), entry => entry.Detail?.Contains(stopFailure.ToString()) == true);
            Assert.True(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(io.GetOutput(OutputIo.NgConveyorRun));
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NgConveyorClearsRunAndSpeedBeforeStarting(bool manual)
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var conveyor = services.GetRequiredService<NgCarrierConveyor>();
        var hardware = services.GetRequiredService<VirtualIoService>();
        io.Initialize();
        hardware.AutoResponseEnabled = false;
        hardware.SetInputs((InputIo.NgShuttleUp, true), (InputIo.NgShuttleDown, false),
            (InputIo.NgConveyorStopperUp, true), (InputIo.NgConveyorStopperDown, false),
            (InputIo.NgConveyorPosition2Occupied, true));
        var writes = new List<(OutputIo, bool)>();
        long directionSetAt = 0;
        TimeSpan startDelay = default;
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output is OutputIo.NgConveyorRun or OutputIo.NgConveyorNormalSpeed or OutputIo.NgConveyorReverse)
                writes.Add((output, on));
            if (output == OutputIo.NgConveyorReverse && !on)
                directionSetAt = Stopwatch.GetTimestamp();
            if (output == OutputIo.NgConveyorRun && on)
                startDelay = Stopwatch.GetElapsedTime(directionSetAt);
        };
        using var stop = new CancellationTokenSource();
        var run = manual ? conveyor.RunMotorAsync(stop.Token) : conveyor.RunAsync(stop.Token);
        try
        {
            await WaitForOutputAsync(hardware, OutputIo.NgConveyorRun, true);
            Assert.Equal(new[]
            {
                (OutputIo.NgConveyorRun, false),
                (OutputIo.NgConveyorNormalSpeed, false),
                (OutputIo.NgConveyorNormalSpeed, true),
                (OutputIo.NgConveyorReverse, false),
                (OutputIo.NgConveyorRun, true),
            }, writes);
            Assert.True(startDelay >= TimeSpan.FromMilliseconds(90), $"NG start delay: {startDelay.TotalMilliseconds:F1} ms");
        }
        finally
        {
            stop.Cancel();
            if (manual)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            else
                await run;
        }
    }

    [Theory]
    [InlineData(OutputIo.MainConveyorRun, OutputIo.MainConveyorReadyToFront2)]
    [InlineData(OutputIo.NgConveyorRun, OutputIo.NgCarrierEjectCompleteLamp)]
    public async Task ConveyorCancellationRetainsFailedStopWhenCleanupSucceeds(
        OutputIo motor,
        OutputIo handshake)
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        io.Initialize();
        using var cancellation = new CancellationTokenSource();
        var run = motor == OutputIo.MainConveyorRun
            ? services.GetRequiredService<IBTM.Conveyor.MainConveyor>().RunMotorAsync(cancellation.Token)
            : services.GetRequiredService<IBTM.NgConveyor.NgCarrierConveyor>().RunMotorAsync(cancellation.Token);
        var stopFailure = new IOException("First motor STOP failed.");
        var speed = motor == OutputIo.MainConveyorRun
            ? OutputIo.MainConveyorNormalSpeed : OutputIo.NgConveyorNormalSpeed;
        var speedFailure = new IOException("First normal-speed OFF failed.");
        var stopAttempts = 0;
        var speedAttempts = 0;
        await WaitUntilAsync(() => io.GetOutput(motor));
        Assert.True(io.GetOutput(speed));
        io.SetOutput(handshake, true);
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == motor && !on && Interlocked.Increment(ref stopAttempts) == 1)
                throw stopFailure;
            if (output == speed && !on && Interlocked.Increment(ref speedAttempts) == 1)
                throw speedFailure;
        };
        try
        {
            var cancellationFailure = Record.Exception(cancellation.Cancel);
            var runFailure = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Null(cancellationFailure);
            Assert.Contains(stopFailure, Assert.IsType<AggregateException>(runFailure).Flatten().InnerExceptions);
            Assert.Contains(speedFailure, ((AggregateException)runFailure).Flatten().InnerExceptions);
            Assert.False(io.GetOutput(motor));
            Assert.False(io.GetOutput(speed));
            Assert.False(io.GetOutput(handshake));
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            cancellation.Cancel();
            await Record.ExceptionAsync(() => run);
        }
    }

    [Theory]
    [InlineData(OutputIo.MainConveyorRun, OutputIo.MainConveyorReadyToFront2)]
    [InlineData(OutputIo.NgConveyorRun, OutputIo.NgCarrierEjectCompleteLamp)]
    public async Task ManualStopStillClearsHandshakeWhenMotorCancellationFails(
        OutputIo motor,
        OutputIo handshake)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        var row = services.GetRequiredService<ManualHardwareViewModel>().Conveyors
            .Single(row => row.Io.Signal == motor);
        var run = row.RunCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => io.GetOutput(motor));
        io.SetOutput(handshake, true);
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == motor && !on)
                throw new IOException("Motor OFF failed.");
        };
        try
        {
            await row.StopCommand.ExecuteAsync(null);
            await run.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(io.GetOutput(handshake));
            Assert.Contains("Motor OFF failed.", row.ActionMessage);
            Assert.False(io.GetOutput(motor == OutputIo.MainConveyorRun
                ? OutputIo.MainConveyorNormalSpeed : OutputIo.NgConveyorNormalSpeed));
            Assert.True(services.GetRequiredService<MachineState>().IsError);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            row.RunCommand.Cancel();
            await run;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task SupplyStopDuringSmemaModeReadDoesNotTurnReadyBackOn()
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var physicalIo = services.GetRequiredService<VirtualIoService>();
        var supply = services.GetRequiredService<PcbSupplier>();
        io.Initialize();
        physicalIo.SetInput(InputIo.AutoMode, false);
        using var stop = new CancellationTokenSource();
        var lateReady = false;
        io.BeforeInputRead = input =>
        {
            if (input != InputIo.AutoMode)
                return;
            io.BeforeInputRead = null;
            stop.Cancel();
        };
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.PcbSupplyReadyToFront1 && on && stop.IsCancellationRequested)
                lateReady = true;
        };
        await supply.RunAsync(services.GetRequiredService<IBTM.PcbPlacement.PcbPlacer>(), stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.False(lateReady);
        Assert.False(io.GetOutput(OutputIo.PcbSupplyReadyToFront1));
    }

    [Fact]
    public async Task SupplyStopDuringCompletionModeReadKeepsReadyOn()
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var physicalIo = services.GetRequiredService<VirtualIoService>();
        var supply = services.GetRequiredService<PcbSupplier>();
        io.Initialize();
        physicalIo.SetInput(InputIo.AutoMode, false);
        physicalIo.SetInput(InputIo.PcbSupplyAvailableFromFront1, true);
        io.SetOutput(OutputIo.PcbSupplyReadyToFront1, true);
        using var stop = new CancellationTokenSource();
        io.BeforeInputRead = input =>
        {
            if (input != InputIo.AutoMode)
                return;
            io.BeforeInputRead = null;
            stop.Cancel();
        };
        Assert.Throws<OperationCanceledException>(() => supply.SetUpstreamReady(false, stop.Token));
        Assert.True(io.GetOutput(OutputIo.PcbSupplyReadyToFront1));
        supply.StopUpstream();
        Assert.True(io.GetOutput(OutputIo.PcbSupplyReadyToFront1));
    }

    [Fact]
    public async Task StopDuringRearReadyReadDoesNotRestartDischargeMotor()
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var physicalIo = services.GetRequiredService<VirtualIoService>();
        var conveyor = services.GetRequiredService<IBTM.Conveyor.MainConveyor>();
        var inspection = services.GetRequiredService<InspectionStation>();
        services.GetRequiredService<UnitSettings>().Inspection = false;
        io.Initialize();
        physicalIo.SetInput(InputIo.AutoMode, false);
        VirtualTestSupport.SetCarrier(physicalIo, InputIo.InspectionHeatSink1Present, true);
        await inspection.Station.SeatAsync(CancellationToken.None);
        inspection.Station.Complete(inspection.Station.CurrentJob);
        physicalIo.SetInput(InputIo.MainConveyorReadyFromRear, true);
        using var stop = new CancellationTokenSource();
        var stoppedDuringRead = false;
        var lateRun = false;
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.MainConveyorRun && on && stop.IsCancellationRequested)
                lateRun = true;
            if (output != OutputIo.MainConveyorForward || !on)
                return;
            io.BeforeInputRead = input =>
            {
                if (input != InputIo.MainConveyorReadyFromRear)
                    return;
                io.BeforeInputRead = null;
                stoppedDuringRead = true;
                stop.Cancel();
            };
        };

        await conveyor.RunAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(stoppedDuringRead);
        Assert.False(lateRun);
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
        Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
    }

    [Fact]
    public async Task ConveyorStopDuringSmemaModeReadDoesNotTurnReadyBackOn()
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var physicalIo = services.GetRequiredService<VirtualIoService>();
        var conveyor = services.GetRequiredService<IBTM.Conveyor.MainConveyor>();
        io.Initialize();
        physicalIo.SetInput(InputIo.AutoMode, false);
        await ((IIoService)io).SetOutputAndWaitAsync(OutputIo.PcbPlacementStopperUp, true);
        using var stop = new CancellationTokenSource();
        var lateReady = false;
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.MainConveyorReadyToFront2 && on && stop.IsCancellationRequested)
                lateReady = true;
            if (output != OutputIo.MainConveyorAvailableToRear || on || !conveyor.IsRunning)
                return;
            io.BeforeInputRead = input =>
            {
                if (input != InputIo.AutoMode)
                    return;
                io.BeforeInputRead = null;
                stop.Cancel();
            };
        };
        await conveyor.RunAsync(stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.False(lateReady);
        Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
    }

    [Fact]
    public async Task SmemaFailureDuringReceiveStopsTheSequenceAndReportsTheFailure()
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var physicalIo = services.GetRequiredService<VirtualIoService>();
        var conveyor = services.GetRequiredService<IBTM.Conveyor.MainConveyor>();
        services.GetRequiredService<IBTM.Conveyor.ConveyorSettings>().CarrierStopDelaySeconds = 0;
        io.Initialize();
        physicalIo.SetInput(InputIo.AutoMode, false);
        physicalIo.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
        var failure = new IOException("SMEMA output update failed during receipt.");
        io.BeforeOutputWrite = (output, value) =>
        {
            if (output == OutputIo.MainConveyorRun && value)
                physicalIo.SetInputs(
                    (InputIo.PcbPlacementHeatSink1Present, true),
                    (InputIo.PcbPlacementHeatSink2Present, true));
            if (output == OutputIo.MainConveyorReadyToFront2 && !value
                && conveyor.IsRunning
                && io.GetInput(InputIo.PcbPlacementBackupPlateUp)
                && io.GetInput(InputIo.PcbPlacementStopperDown))
            {
                io.BeforeOutputWrite = null;
                throw failure;
            }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var reported = await Assert.ThrowsAsync<IOException>(() => conveyor.RunAsync(stop.Token));
            Assert.Same(failure, reported);
            Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
            Assert.False(io.GetOutput(OutputIo.MainConveyorReadyToFront2));
            Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
        }
        finally
        {
            io.BeforeOutputWrite = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupplyReadyDoesNotSignalCompletionOnStopOrEmergency(bool emergency)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        io.AutoResponseEnabled = false;
        io.SetInput(InputIo.AutoMode, false);
        io.SetInput(InputIo.PcbSupplyAvailableFromFront1, true);
        io.SetOutput(OutputIo.PcbSupplyReadyToFront1, true);
        try
        {
            if (emergency)
                io.SetInput(InputIo.EmergencyStop1Pressed, true);
            else
                machine.Stop();

            Assert.True(io.GetOutput(OutputIo.PcbSupplyReadyToFront1));
            io.SetInput(InputIo.PcbSupplyAvailableFromFront1, false);
            machine.Stop();
            Assert.False(io.GetOutput(OutputIo.PcbSupplyReadyToFront1));
        }
        finally
        {
            io.SetInput(InputIo.EmergencyStop1Pressed, false);
            io.SetInput(InputIo.PcbSupplyAvailableFromFront1, false);
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task SupplyReadySurvivesStartupResetAndModeChangesWithOccupiedUpstream()
    {
        await using var services = CreateServices();
        var signals = services.GetRequiredService<VirtualIoService>();
        signals.AutoResponseEnabled = false;
        signals.SetInput(InputIo.PcbSupplyAvailableFromFront1, true);
        signals.SetOutput(OutputIo.PcbSupplyReadyToFront1, true);
        var io = services.GetRequiredService<StartupIo>();
        var machine = services.GetRequiredService<MachineController>();
        var offWrites = 0;
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.PcbSupplyReadyToFront1 && !on)
                Interlocked.Increment(ref offWrites);
        };
        try
        {
            // Manual mode's test input is OFF, but the actual upstream carrier is present.
            await machine.InitializeAsync();
            Assert.False(services.GetRequiredService<PcbSupplier>().UpstreamCarrierAvailable);
            Assert.True(signals.GetOutput(OutputIo.PcbSupplyReadyToFront1));
            Assert.Equal(0, offWrites);

            services.GetRequiredService<MachineState>().SetError(
                MachineAlarm.IoCommunication, new IOException("Request control recovery."));
            var initializations = io.Initializations;
            await machine.ResetAsync();
            Assert.Equal(initializations + 1, io.Initializations);
            Assert.True(signals.GetOutput(OutputIo.PcbSupplyReadyToFront1));

            signals.SetInput(InputIo.AutoMode, false);
            signals.SetInput(InputIo.AutoMode, true);
            machine.Stop();
            Assert.True(signals.GetOutput(OutputIo.PcbSupplyReadyToFront1));
        }
        finally
        {
            await machine.ShutdownAsync();
            io.BeforeOutputWrite = null;
        }
        Assert.True(signals.GetOutput(OutputIo.PcbSupplyReadyToFront1));
        Assert.Equal(0, offWrites);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupplyStopPreservesReadyWhenCarrierInputCannotBeRead(bool manualMode)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        var signals = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        signals.AutoResponseEnabled = false;
        signals.SetInput(InputIo.AutoMode, manualMode);
        signals.SetInput(InputIo.PcbSupplyAvailableFromFront1, true);
        signals.SetOutput(OutputIo.PcbSupplyReadyToFront1, true);
        var failure = new IOException("Supply carrier feedback is unavailable.");
        io.BeforeInputRead = input =>
        {
            if (input == InputIo.PcbSupplyAvailableFromFront1)
                throw failure;
        };
        try
        {
            var stopped = Assert.Throws<AggregateException>(machine.Stop);
            Assert.Contains(failure, stopped.Flatten().InnerExceptions);
            Assert.True(signals.GetOutput(OutputIo.PcbSupplyReadyToFront1));
        }
        finally
        {
            io.BeforeInputRead = null;
            signals.SetInput(InputIo.PcbSupplyAvailableFromFront1, false);
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(OutputIo.MainConveyorRun)]
    [InlineData(OutputIo.MainConveyorReadyToFront2)]
    [InlineData(OutputIo.NgConveyorRun)]
    [InlineData(OutputIo.NgCarrierEjectLamp)]
    public async Task StopAttemptsEveryDeviceAndPreservesWriteFailures(OutputIo failedOutput)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        var writes = new List<OutputIo>();
        io.SetOutput(OutputIo.MainConveyorReadyToFront2, true);
        io.SetOutput(OutputIo.MainConveyorAvailableToRear, true);
        io.SetOutput(OutputIo.NgCarrierEjectLamp, true);
        io.SetOutput(OutputIo.NgCarrierEjectCompleteLamp, true);
        var conveyorFailure = new IOException("Main conveyor STOP failed.");
        var shootingFailure = new IOException("Shoot output OFF failed.");
        io.BeforeOutputWrite = (output, value) =>
        {
            Assert.Equal(output == OutputIo.ShootingFeederOff, value);
            writes.Add(output);
            if (output == failedOutput)
                throw conveyorFailure;
            if (output == OutputIo.ShootBolt)
                throw shootingFailure;
        };
        try
        {
            var failure = Assert.Throws<AggregateException>(machine.Stop);
            var failures = failure.Flatten().InnerExceptions;
            Assert.Equal(2, failures.Count);
            Assert.Contains(conveyorFailure, failures);
            Assert.Contains(shootingFailure, failures);
            Assert.Contains(OutputIo.MainConveyorReadyToFront2, writes);
            Assert.Contains(OutputIo.MainConveyorAvailableToRear, writes);
            Assert.False(io.GetOutput(OutputIo.MainConveyorAvailableToRear));
            Assert.Contains(OutputIo.ShootingFeederOff, writes);
            Assert.Contains(OutputIo.ShootingEscapeForward, writes); // Return backward even if air OFF fails.
            Assert.Contains(OutputIo.NgConveyorRun, writes);
            Assert.Contains(OutputIo.NgCarrierEjectLamp, writes);
            Assert.Contains(OutputIo.NgCarrierEjectCompleteLamp, writes);
            Assert.False(io.GetOutput(OutputIo.NgCarrierEjectCompleteLamp));
            Assert.Contains(OutputIo.PcbSupplyReadyToFront1, writes);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(OutputIo.MainConveyorRun, true)]
    [InlineData(OutputIo.NgConveyorRun, true)]
    [InlineData(OutputIo.NgConveyorRun, false)]
    public async Task ConveyorRunFailureSurvivesOutputCleanupFailure(OutputIo motor, bool manual)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        var runError = new IOException("Conveyor operation failed.");
        var stopError = new IOException("Conveyor cleanup failed.");
        var trigger = !manual
            ? OutputIo.NgCarrierEjectCompleteLamp
            : motor == OutputIo.MainConveyorRun ? OutputIo.MainConveyorForward : OutputIo.NgConveyorReverse;
        if (!manual)
            io.SetOutput(OutputIo.NgCarrierEjectCompleteLamp, true);
        var attempted = false;
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == trigger && !attempted)
            {
                attempted = true;
                throw runError;
            }
            if (attempted && output == motor && !on)
                throw stopError;
        };
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var run = motor == OutputIo.MainConveyorRun
                ? services.GetRequiredService<IBTM.Conveyor.MainConveyor>().RunMotorAsync(stop.Token)
                : manual
                    ? services.GetRequiredService<IBTM.NgConveyor.NgCarrierConveyor>().RunMotorAsync(stop.Token)
                    : services.GetRequiredService<IBTM.NgConveyor.NgCarrierConveyor>().RunAsync(stop.Token);
            var failure = await Assert.ThrowsAsync<AggregateException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(new[] { runError, stopError }, failure.Flatten().InnerExceptions);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(TransferFailureStep.Receive)]
    [InlineData(TransferFailureStep.Transfer)]
    [InlineData(TransferFailureStep.Discharge)]
    [InlineData(TransferFailureStep.NgConveyor)]
    [InlineData(TransferFailureStep.ShootBolt)]
    [InlineData(TransferFailureStep.PcbSupply)]
    [InlineData(TransferFailureStep.BoltFeeder)]
    public async Task TransferStepPreservesOperationAndCleanupFailures(TransferFailureStep step)
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var physicalIo = services.GetRequiredService<VirtualIoService>();
        var conveyor = services.GetRequiredService<IBTM.Conveyor.MainConveyor>();
        io.Initialize();
        physicalIo.SetInput(InputIo.AutoMode, false);
        if (step == TransferFailureStep.Receive)
            physicalIo.SetInput(InputIo.MainConveyorEntryCarrierDetected, true);
        if (step == TransferFailureStep.Transfer)
        {
            var work = services.GetRequiredService<IBTM.PcbPlacement.PcbPlacer>().Station;
            VirtualTestSupport.SetCarrier(physicalIo, InputIo.PcbPlacementHeatSink1Present, true);
            await work.SeatAsync(CancellationToken.None);
            work.Complete(work.CurrentJob);
        }
        if (step == TransferFailureStep.Discharge)
        {
            services.GetRequiredService<UnitSettings>().Inspection = false;
            var work = services.GetRequiredService<InspectionStation>();
            VirtualTestSupport.SetCarrier(physicalIo, InputIo.InspectionHeatSink1Present, true);
            await work.Station.SeatAsync(CancellationToken.None);
            work.Station.Complete(work.Station.CurrentJob);
            physicalIo.SetInput(InputIo.MainConveyorReadyFromRear, true);
        }
        if (step == TransferFailureStep.BoltFeeder)
            physicalIo.SetInput(InputIo.ShootingEscapeBackward, true);
        if (step == TransferFailureStep.ShootBolt)
            physicalIo.SetInput(InputIo.ShootingFeederBoltDetected, true);

        var output = step switch
        {
            TransferFailureStep.NgConveyor => OutputIo.NgConveyorRun,
            TransferFailureStep.ShootBolt => OutputIo.ShootBolt,
            TransferFailureStep.PcbSupply => OutputIo.PcbSupplyReadyToFront1,
            TransferFailureStep.BoltFeeder => OutputIo.ShootingFeederOff,
            _ => OutputIo.MainConveyorRun,
        };
        var runError = new IOException("Transfer step failed.");
        var stopError = new IOException("Transfer output OFF failed.");
        var handshakeError = new IOException("Transfer handshake OFF failed.");
        var handshake = step switch
        {
            TransferFailureStep.Receive => OutputIo.MainConveyorReadyToFront2,
            TransferFailureStep.Discharge => OutputIo.MainConveyorAvailableToRear,
            _ => (OutputIo?)null,
        };
        var started = false;
        var stopFailed = false;
        var handshakeFailed = false;
        io.BeforeOutputWrite = (signal, on) =>
        {
            if (signal == output && on == (output != OutputIo.ShootingFeederOff))
            {
                started = true;
                throw runError;
            }
            if (started && signal == output && on == (output == OutputIo.ShootingFeederOff) && !stopFailed)
            {
                stopFailed = true;
                throw stopError;
            }
            if (started && signal == handshake && !on && !handshakeFailed)
            {
                handshakeFailed = true;
                throw handshakeError;
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var run = step switch
            {
                TransferFailureStep.NgConveyor => services.GetRequiredService<IBTM.NgConveyor.NgCarrierConveyor>()
                    .RunUntilAsync(InputIo.NgConveyorPosition1Occupied, timeout.Token),
                TransferFailureStep.ShootBolt => services.GetRequiredService<IBTM.BoltFastening.BoltFasteningStation>()
                    .ShootBoltAsync(timeout.Token),
                TransferFailureStep.PcbSupply => services.GetRequiredService<IBTM.PcbSupply.PcbSupplier>()
                    .RunAsync(services.GetRequiredService<IBTM.PcbPlacement.PcbPlacer>(), timeout.Token),
                TransferFailureStep.BoltFeeder => services.GetRequiredService<IBTM.BoltFeeder.BoltFeederUnit>()
                    .RunAsync(timeout.Token),
                _ => conveyor.RunAsync(timeout.Token),
            };
            var failure = await Assert.ThrowsAsync<AggregateException>(() => run);
            var expected = handshake is null ? new[] { runError, stopError } : new[] { runError, stopError, handshakeError };
            var failures = failure.Flatten().InnerExceptions;
            Assert.Equal(expected.Length, failures.Count);
            Assert.All(expected, error => Assert.Contains(error, failures));
        }
        finally
        {
            io.BeforeOutputWrite = null;
        }
    }

    [Fact]
    public async Task MainConveyorStopPreservesCancellationAndOutputFailures()
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var conveyor = services.GetRequiredService<IBTM.Conveyor.MainConveyor>();
        io.Initialize();
        var cancelError = new IOException("Conveyor cancellation callback failed.");
        var stopError = new IOException("Conveyor output OFF failed.");
        using var cancellation = new CancellationTokenSource();
        var run = conveyor.RunMotorAsync(cancellation.Token);
        var stopAttempts = 0;
        io.BeforeOutputWrite = (output, on) =>
        {
            if (output == OutputIo.MainConveyorRun && !on)
                throw Interlocked.Increment(ref stopAttempts) == 1 ? cancelError : stopError;
        };
        try
        {
            cancellation.Cancel();
            var failure = await Assert.ThrowsAsync<AggregateException>(() => run);
            Assert.Contains(cancelError, failure.Flatten().InnerExceptions);
            Assert.Contains(stopError, failure.Flatten().InnerExceptions);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(run.IsCompleted);
        }
    }

    [Fact]
    public async Task FasteningRunPreservesFailureWhenShootingCleanupFails()
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var physicalIo = services.GetRequiredService<VirtualIoService>();
        var work = services.GetRequiredService<BoltFasteningStation>().Station;
        io.Initialize();
        VirtualTestSupport.SetCarrier(physicalIo, InputIo.BoltFasteningHeatSink1Present, true);
        await work.SeatAsync(CancellationToken.None);
        var runError = new IOException("Fastening carrier feedback failed.");
        var stopError = new IOException("Shooting output OFF failed.");
        var station = services.GetRequiredService<IBTM.BoltFastening.BoltFasteningStation>();
        io.BeforeInputRead = input =>
        {
            if (input == InputIo.BoltFasteningHeatSink1Present)
            {
                io.BeforeInputRead = null;
                throw runError;
            }
        };
        io.BeforeOutputWrite = (output, _) =>
        {
            if (output == OutputIo.ShootBolt)
                throw stopError;
        };
        try
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => station.RunAsync());
            Assert.Equal(new Exception[] { runError, stopError }, failure.InnerExceptions);
        }
        finally
        {
            io.BeforeInputRead = null;
            io.BeforeOutputWrite = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAndShutdownPreserveCancellationAndOutputFailures(bool shuttingDown)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        using var operation = services.GetRequiredService<OperationCancellation>().Link();
        var cancelError = new IOException("Active command STOP failed.");
        var outputError = new IOException("Conveyor output STOP failed.");
        var cancellationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = operation.Token.Register(() =>
        {
            cancellationStarted.TrySetResult();
            throw cancelError;
        });
        io.BeforeOutputWrite = (output, _) =>
        {
            if (output == OutputIo.MainConveyorRun)
                throw outputError;
        };
        try
        {
            AggregateException failure;
            if (shuttingDown)
            {
                var shutdown = machine.ShutdownAsync();
                Assert.False(shutdown.IsCompleted);
                Assert.False(services.GetRequiredService<MachineFeedbackMonitor>().Completion.IsCompleted);
                await cancellationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
                operation.Dispose();
                failure = await Assert.ThrowsAsync<AggregateException>(
                    () => shutdown.WaitAsync(TimeSpan.FromSeconds(2)));
                Assert.True(services.GetRequiredService<MachineFeedbackMonitor>().Completion.IsCompleted);
            }
            else
            {
                failure = Assert.Throws<AggregateException>(machine.Stop);
            }

            var failures = failure.Flatten().InnerExceptions;
            Assert.Contains(cancelError, failures);
            Assert.Contains(outputError, failures);
        }
        finally
        {
            io.BeforeOutputWrite = null;
            operation.Dispose();
            var cleanupError = await Record.ExceptionAsync(machine.ShutdownAsync);
            if (shuttingDown)
            {
                var error = Assert.IsType<AggregateException>(cleanupError);
                Assert.Same(cancelError, Assert.Single(error.Flatten().InnerExceptions));
            }
            else
            {
                Assert.Null(cleanupError);
            }
        }
    }

    [Theory]
    [InlineData(OutputIo.MainConveyorRun)]
    [InlineData(OutputIo.NgConveyorRun)]
    public async Task StopDuringManualConveyorAdmissionDoesNotStartMotor(OutputIo output)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var started = false;
        io.BeforeInputRead = input =>
        {
            if (input != InputIo.AutoMode)
                return;
            io.BeforeInputRead = null;
            machine.Stop();
        };
        io.BeforeOutputWrite = (signal, value) =>
        {
            if (signal == output && value)
            {
                started = true;
                stop.Cancel();
            }
        };
        try
        {
            await machine.RunManualConveyorAsync(output, stop.Token);

            Assert.False(started);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
            Assert.False(services.GetRequiredService<MachineState>().IsError);
        }
        finally
        {
            io.BeforeInputRead = null;
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task IndividualHomeDoesNotStartAfterStopDuringBusyRead()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        var homeStarted = false;
        state.Changed += () => homeStarted |= state.IsHoming;
        io.BeforeOutputRead = _ => machine.Stop();
        try
        {
            await machine.HomeAsync(MotionGroup.InspectionGantry, CancellationToken.None);

            Assert.False(homeStarted);
            Assert.False(state.IsError);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            io.BeforeOutputRead = null;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeachingCommandDoesNotStartAfterStopDuringBusyRead(bool outputCommand)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        var outputs = services.GetRequiredService<VirtualIoService>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var motion = services.GetRequiredService<InspectionStation>().Motion.Feedback;
        await machine.InitializeAsync();
        await machine.HomeAsync(CancellationToken.None);
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        var started = false;
        motion.MovingChanged += moving =>
        {
            if (!moving)
                return;
            started = true;
            machine.Stop();
        };
        outputs.OutputChanged += (output, value) =>
        {
            if (output == OutputIo.NgCarrierPickupDown && value)
                started = true;
        };
        io.BeforeOutputRead = _ => machine.Stop();
        try
        {
            if (outputCommand)
                await machine.SetTeachingOutputAsync(
                    services.GetRequiredService<IoSignals>().Outputs[OutputIo.NgCarrierPickupDown], default, default);
            else
                await teaching.JogCommand.ExecuteAsync(TeachingDirection.XPlus).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(started);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
            Assert.False(services.GetRequiredService<MachineState>().IsError);
        }
        finally
        {
            io.BeforeOutputRead = null;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShootBoltDoesNotTurnOnAfterStopDuringItsOutputRead(bool diagnostic)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        var stopped = false;
        var started = false;
        io.BeforeOutputWrite = (output, value) => started |= output == OutputIo.ShootBolt && value;
        io.BeforeOutputRead = StopAtShotRead;
        try
        {
            var output = services.GetRequiredService<IoSignals>().Outputs[OutputIo.ShootBolt];
            if (diagnostic)
                new OutputSignalRow(output, machine).ToggleCommand.Execute(null);
            else
                await machine.SetTeachingOutputAsync(output, default, default);

            Assert.True(stopped);
            Assert.False(started);
            Assert.False(io.GetOutput(OutputIo.ShootBolt));
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
            Assert.False(services.GetRequiredService<MachineState>().IsError);
        }
        finally
        {
            io.BeforeOutputRead = null;
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }

        void StopAtShotRead(OutputIo output)
        {
            if (output == OutputIo.ShootBolt)
            {
                stopped = true;
                machine.Stop();
            }
            else
                io.BeforeOutputRead = StopAtShotRead;
        }
    }

    [Theory]
    [InlineData(OutputIo.MainConveyorRun)]
    [InlineData(OutputIo.NgConveyorRun)]
    public async Task ManualConveyorReadFailureWaitsForDeviceCleanup(OutputIo output)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var operations = services.GetRequiredService<OperationCancellation>();
        var io = services.GetRequiredService<StartupIo>();
        var outputs = services.GetRequiredService<VirtualIoService>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        outputs.AutoResponseEnabled = false;
        var readFailure = new IOException("Manual RUN output read failed.");
        var cleanupOutput = output == OutputIo.MainConveyorRun
            ? OutputIo.MainConveyorAvailableToRear
            : OutputIo.NgCarrierEjectCompleteLamp;
        var cleanupReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCleanup = new ManualResetEventSlim();
        var started = false;
        var cleanupWrites = 0;
        io.BeforeOutputWrite = (signal, value) =>
        {
            if (signal == output && value)
                started = true;
            if (started && signal == cleanupOutput && !value)
            {
                Interlocked.Increment(ref cleanupWrites);
                cleanupReached.TrySetResult();
                Assert.True(releaseCleanup.Wait(TimeSpan.FromSeconds(2)));
            }
        };
        io.OutputReadError = readFailure;
        var run = Task.Run(() => machine.RunManualConveyorAsync(output, CancellationToken.None));
        try
        {
            await cleanupReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(outputs.GetOutput(output));
            Assert.False(run.IsCompleted);
            Assert.True(operations.HasActiveOperations);
            releaseCleanup.Set();
            Assert.Same(
                readFailure,
                await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(TimeSpan.FromSeconds(2))));
            Assert.Equal(1, cleanupWrites);
            Assert.False(operations.HasActiveOperations);
            Assert.Equal(MachineAlarm.IoCommunication, state.Alarm);
        }
        finally
        {
            releaseCleanup.Set();
            io.BeforeOutputWrite = null;
            io.OutputReadError = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task LightTestAvailabilityReadFailureStopsTestAndReportsAlarm()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        var settings = services.GetRequiredService<SettingsViewModel>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        var testing = settings.TestLightCommand.ExecuteAsync(null);
        try
        {
            await WaitUntilAsync(() => settings.PendingLightOffChannel is not null);
            var failure = new IOException("Lighting test manual input read failed.");
            io.BeforeInputRead = input =>
            {
                if (input != InputIo.AutoMode)
                    return;
                io.BeforeInputRead = null;
                throw failure;
            };

            Assert.Null(Record.Exception(state.Refresh));
            await testing.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Null(settings.PendingLightOffChannel);
            Assert.Equal(MachineAlarm.IoCommunication, state.Alarm);
            Assert.Contains(failure.Message, state.AlarmDetail);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            io.BeforeInputRead = null;
            machine.Stop();
            await testing;
            await settings.ShutdownAsync();
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task AdcDiagnosticAvailabilityReadFailureStopsMotorAndReportsAlarm()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        var headIo = new VirtualIoService(VirtualTestSupport.Outputs(), new());
        using var bus = new AdcControllerStub { SuppressCompletion = true };
        bus.BindIo(headIo, FasteningHead.Pickup);
        using var diagnostics = new AdcProtocolViewModel(
            bus, new VirtualAdcBus(), headIo,
            services.GetRequiredService<MachineSettings>().Hantas, machine, state);
        var testing = diagnostics.StartCommand.ExecuteAsync(null);
        try
        {
            await WaitUntilAsync(() => headIo.GetOutput(OutputIo.PickupBoltStart));
            var failure = new IOException("ADC diagnostic safety input read failed.");
            io.BeforeInputRead = input =>
            {
                if (input != InputIo.AutoMode)
                    return;
                io.BeforeInputRead = null;
                throw failure;
            };

            Assert.Null(Record.Exception(state.Refresh));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => testing.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.False(headIo.GetOutput(OutputIo.PickupBoltStart));
            Assert.Equal(MachineAlarm.IoCommunication, state.Alarm);
            Assert.Contains(failure.Message, state.AlarmDetail);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            io.BeforeInputRead = null;
            machine.Stop();
            await CommandShutdown.WaitAsync(testing);
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task AdcDiagnosticsDoNotAcquireControlAfterStopDuringAdmission()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        io.BeforeOutputRead = _ => machine.Stop();
        try
        {
            Assert.Throws<OperationCanceledException>(() =>
            {
                using var operation = machine.BeginAdcProtocol(CancellationToken.None);
            });
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
        }
        finally
        {
            io.BeforeOutputRead = null;
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HomePreparationReportsInputReadFailureBeforeAnyActuation(bool operationStarted)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var operations = services.GetRequiredService<OperationCancellation>();
        var io = services.GetRequiredService<StartupIo>();
        services.GetRequiredService<VirtualIoService>().SetInput(InputIo.ServoMainContactorOn, true);
        await machine.InitializeAsync();
        await WaitUntilAsync(() => machine.IsHomeAllowed);
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        Assert.True(machine.IsHomeAllowed);
        var failure = new IOException("PCB input became unavailable before cylinder raise.");
        var readsFailed = 0;
        var cylinderWrites = 0;
        io.BeforeInputRead = input =>
        {
            if (input != InputIo.PcbPlacementPcbDetected
                || state.IsHoming != operationStarted)
                return;
            Assert.True(operations.HasActiveOperations); // Admission already owns the STOP token.
            io.BeforeInputRead = null;
            readsFailed++;
            throw failure;
        };
        io.BeforeOutputWrite = (output, _) =>
        {
            if (output is OutputIo.PcbPlacementHandlerDown or OutputIo.PcbPlacementIpmDown
                or OutputIo.PickupHeadDown or OutputIo.ShootingHeadDown or OutputIo.NgCarrierPickupDown)
                cylinderWrites++;
        };
        try
        {
            var escaped = await Record.ExceptionAsync(() => machine.HomeAsync(CancellationToken.None));

            Assert.Null(escaped);
            Assert.Equal(1, readsFailed);
            Assert.Equal(0, cylinderWrites);
            Assert.Equal(MachineAlarm.MotionUnavailable, state.Alarm);
            Assert.Equal(failure.ToString(), state.AlarmDetail);
            Assert.False(operations.HasActiveOperations);
            Assert.False(state.IsRunning);
            Assert.True(machine.IsResetAllowed);
        }
        finally
        {
            io.BeforeInputRead = null;
            io.BeforeOutputWrite = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task HomeStopsAndReportsInputReadFailureFromStateNotification()
    {
        var settings = new MachineSettings();
        settings.BoltFastening.Motion.ZHome.SearchSpeed = 1;
        await using var services = CreateServices(settings);
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        services.GetRequiredService<VirtualIoService>().SetInput(InputIo.ServoMainContactorOn, true);
        await machine.InitializeAsync();
        await WaitUntilAsync(() => machine.IsHomeAllowed);
        await services.GetRequiredService<MachineFeedbackMonitor>().StopAsync();
        await machine.HomeAsync(CancellationToken.None);
        var motion = services.GetRequiredKeyedService<IXyMotion>(MotionGroup.BoltFastening);
        await motion.MoveAxisAsync(MotionAxis.Z, 10, 1_000);
        var homing = machine.HomeAsync(CancellationToken.None);
        await WaitUntilAsync(() => state.IsHoming && motion.GetAxisState(MotionAxis.Z).InMotion);
        var failure = new IOException("Placement PCB input read failed during HOME notification.");
        var notificationThread = Environment.CurrentManagedThreadId;
        io.BeforeInputRead = input =>
        {
            if (input != InputIo.PcbPlacementPcbDetected
                || Environment.CurrentManagedThreadId != notificationThread)
                return;
            io.BeforeInputRead = null;
            throw failure;
        };
        try
        {
            Assert.True(state.IsHoming);
            Assert.False(homing.IsCompleted);
            var escaped = Record.Exception(state.Refresh);

            Assert.Null(escaped);
            await homing.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(MachineAlarm.MotionUnavailable, state.Alarm);
            Assert.Equal(failure.ToString(), state.AlarmDetail);
            Assert.False(state.IsHoming);
            Assert.False(state.IsRunning);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
            Assert.False(services.GetRequiredKeyedService<IXyMotion>(MotionGroup.BoltFastening)
                .GetAxisState(MotionAxis.Z).InMotion);
        }
        finally
        {
            io.BeforeInputRead = null;
            machine.Stop();
            await homing;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task StateQueriesBeforeInitializationDoNotReadOutputs()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();

        Assert.False(state.IsRunning);
        Assert.False(machine.IsStartAllowed);
        Assert.False(machine.IsHomeAllowed);
        _ = machine.IsResetAllowed;
        using (services.GetRequiredService<OperationCancellation>().Link())
        {
            Assert.True(state.IsRunning);
            Assert.False(machine.IsResetAllowed);
        }

        Assert.Equal(0, io.ReadsWhileUnavailable);
    }

    [Fact]
    public async Task TeachingHintsAndCaptureAvailabilityBeforeInitializationDoNotReadInputs()
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var station = services.GetRequiredService<TeachingViewModel>();

        foreach (var group in station.TeachingUnits)
        {
            station.SelectedTeachingUnit = group;
            Assert.Equal(TeachingMotionHint.MotionUnavailable, station.MotionHint);
            Assert.False(station.IsTeachCurrentPositionAllowed);
            foreach (var point in station.FilteredPoints.Where(point => point.Storage == TeachingStorage.Handoff))
            {
                station.SelectedPoint = point;
                Assert.Equal(TeachingMotionHint.MotionUnavailable, station.MotionHint);
                Assert.False(station.IsTeachCurrentPositionAllowed);
            }
        }
        Assert.Equal(0, io.ReadsWhileUnavailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitializationFailurePreservesOriginalAlarmAndAllowsReset(bool failCheckReady)
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        var error = new IOException("Original control initialization failure.");
        io.InitializationError = error;
        io.FailCheckReady = failCheckReady;

        await machine.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(2));

        AssertUnavailable(state, machine, error);
        var log = services.GetRequiredService<ApplicationLog>();
        var detail = Assert.Single(log.Snapshot(), entry => entry.Detail?.Contains(error.Message) == true);
        Assert.Equal("Machine alarm: IoCommunication.", detail.Message);
        Assert.Equal(error.ToString(), detail.Detail);
        Assert.True(machine.IsResetAllowed);
        Assert.False(machine.IsStartAllowed);
        Assert.False(machine.IsHomeAllowed);
        Assert.False(state.SetupEnabled);
        Assert.All(
            services.GetRequiredService<IoSignals>().Outputs.Values,
            output => Assert.Null(output.IsOn));
        Assert.Equal(0, io.ReadsWhileUnavailable);
        Assert.Equal(0, io.WritesWhileUnavailable);

        var resetError = new IOException("Control initialization failed again during RESET.");
        io.InitializationError = resetError;
        await machine.ResetAsync().WaitAsync(TimeSpan.FromSeconds(2));
        AssertUnavailable(state, machine, error);
        var resetDetail = Assert.Single(log.Snapshot(), entry => entry.Detail?.Contains(resetError.Message) == true);
        Assert.Equal("Machine alarm remains: IoCommunication.", resetDetail.Message);
        Assert.Equal(resetError.ToString(), resetDetail.Detail);

        io.InitializationError = null;
        await machine.ResetAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => state.Available && state.Alarm == MachineAlarm.None);
        Assert.Equal(MachineAlarm.None, state.Alarm);
        Assert.Null(state.ReadError);
        Assert.Equal(0, io.ReadsWhileUnavailable);
        Assert.Equal(0, io.WritesWhileUnavailable);
        await machine.ShutdownAsync();
    }

    [Fact]
    public async Task LostConnectionDoesNotReplaceTheOriginalFaultWithAnOutputRead()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        var error = new IOException("Original control connection failure.");

        io.Disconnect(error);
        await WaitUntilAsync(() => !state.Available);

        AssertUnavailable(state, machine, error);
        Assert.Contains(
            services.GetRequiredService<ApplicationLog>().Snapshot(),
            entry => entry.Level == "ERROR" && entry.Detail?.Contains(error.Message) == true);
        Assert.True(machine.IsResetAllowed);
        Assert.All(
            services.GetRequiredService<InspectionStation>().Motion.Axes.Values,
            axis => Assert.Equal(AxisCondition.Unavailable, axis.Condition));
        Assert.Equal(0, io.ReadsWhileUnavailable);
        await Assert.ThrowsAsync<AggregateException>(machine.ShutdownAsync);
        Assert.True(io.WritesWhileUnavailable > 0);
    }

    [Fact]
    public async Task ConnectionFailureDuringOutputScanPreservesTheOriginalFault()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        var error = new IOException("Original connection fault during output scan.");
        io.BeforeOutputRead = _ =>
        {
            io.Disconnect(error);
            throw new IOException("Secondary AXT_RT_NOT_OPEN during the in-flight read.");
        };

        state.Refresh();
        await WaitUntilAsync(() => !state.Available);

        AssertUnavailable(state, machine, error);
        Assert.All(
            services.GetRequiredService<InspectionStation>().Motion.Axes.Values,
            axis => Assert.Equal(AxisCondition.Unavailable, axis.Condition));
        Assert.Equal(0, io.ReadsWhileUnavailable);
        await Assert.ThrowsAsync<AggregateException>(machine.ShutdownAsync);
    }

    [Fact]
    public async Task ReadyOutputReadFailureStillFailsClosed()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<StartupIo>();
        await machine.InitializeAsync();
        var error = new IOException("Actual output read failure.");
        try
        {
            machine.ToggleDiagnosticOutput(OutputIo.MainConveyorRun);
            io.OutputReadError = error;
            await WaitUntilAsync(() => state.Alarm == MachineAlarm.IoCommunication);
            Assert.Contains(error.Message, state.AlarmDetail);
            Assert.False(services.GetRequiredService<VirtualIoService>().GetOutput(OutputIo.MainConveyorRun));
            Assert.All(services.GetRequiredService<IoSignals>().Outputs.Values, output => Assert.Null(output.IsOn));
            Assert.Same(error, services.GetRequiredService<MachineFeedbackMonitor>().ReadError);

            io.OutputReadError = null;
            await WaitUntilAsync(() => services.GetRequiredService<MachineFeedbackMonitor>().ReadError is null);
            Assert.Equal(MachineAlarm.IoCommunication, state.Alarm); // Recovery does not acknowledge the alarm.
        }
        finally
        {
            io.OutputReadError = null;
            await machine.ShutdownAsync();
        }
    }

    [Fact]
    public async Task InputAndOutputMonitorsWaitForOperationCleanup()
    {
        await using var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        var signals = services.GetRequiredService<IoSignals>();
        var feedback = services.GetRequiredService<MachineFeedbackMonitor>();
        await machine.InitializeAsync();
        var input = signals.Inputs[InputIo.PcbSupplyPcbDetected];
        var light = signals.Outputs[OutputIo.MachineLight];
        using var operation = services.GetRequiredService<OperationCancellation>().Link();
        try
        {
            // No driver event: the next input/output scan must discover these changes.
            io.PendingInput = (input.Signal, true);
            io.ObservedLight = true;
            await WaitUntilAsync(() => input.IsOn == true && light.IsOn == true);

            var shutdown = machine.ShutdownAsync();
            await WaitUntilAsync(() => operation.Token.IsCancellationRequested);
            Assert.False(shutdown.IsCompleted);
            io.PendingInput = (input.Signal, false);
            io.ObservedLight = false;
            await WaitUntilAsync(() => input.IsOn == false && light.IsOn == false);
            Assert.False(feedback.Completion.IsCompleted);
            operation.Dispose();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(feedback.Completion.IsCompletedSuccessfully);
            var scans = Volatile.Read(ref io.InputScans);
            io.PendingInput = (input.Signal, true);
            await Task.Delay(30);
            Assert.Equal(scans, Volatile.Read(ref io.InputScans));
            Assert.False(input.IsOn);
        }
        finally
        {
            operation.Dispose();
            await machine.ShutdownAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexpectedIoMonitorFailureCannotBeResetIntoAnUnmonitoredMachine(bool inputScan)
    {
        var services = CreateServices();
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<StartupIo>();
        var feedback = services.GetRequiredService<MachineFeedbackMonitor>();
        var error = new InvalidOperationException("Unexpected I/O scan programming error.");
        try
        {
            await machine.InitializeAsync();
            if (inputScan)
                io.InputScanError = error;
            else
                io.OutputReadError = error;
            await WaitUntilAsync(() => ReferenceEquals(error, feedback.Failure));
            await WaitUntilAsync(() => services.GetRequiredService<MachineState>().Alarm == MachineAlarm.IoCommunication);
            io.InputScanError = null;
            io.OutputReadError = null;

            Assert.False(machine.IsResetAllowed);
            await machine.ResetAsync();
            Assert.Same(error, feedback.ReadError);
            Assert.Equal(MachineAlarm.IoCommunication, services.GetRequiredService<MachineState>().Alarm);
            if (inputScan)
            {
                var shutdownError = await Assert.ThrowsAsync<AggregateException>(machine.ShutdownAsync);
                var failures = shutdownError.Flatten().InnerExceptions;
                Assert.Contains(error, failures);
                Assert.Contains(failures, failure => failure is IOException);
            }
            else
            {
                Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(machine.ShutdownAsync));
            }
        }
        finally
        {
            Assert.Same(error, await Record.ExceptionAsync(async () => await services.DisposeAsync()));
        }
    }

    private static void AssertUnavailable(MachineState state, MachineController machine, Exception error)
    {
        Assert.Equal(MachineAlarm.IoCommunication, state.Alarm);
        Assert.False(state.Available);
        Assert.Equal(error.Message, state.AlarmMessage);
        Assert.Contains(error.Message, state.AlarmDetail);
        Assert.Null(state.ReadError);
        Assert.False(machine.IsStartAllowed);
        Assert.False(machine.IsHomeAllowed);
        Assert.False(state.SetupEnabled);
    }

    private static ServiceProvider CreateServices(MachineSettings? settings = null)
    {
        return new ServiceCollection().AddVirtualApplication(
            settings ?? new MachineSettings())
            .AddSingleton<StartupIo>()
            .AddSingleton<IIoService>(provider => provider.GetRequiredService<StartupIo>())
            .BuildServiceProvider();
    }

    // Physical I/O starts closed; the regular VirtualIoService starts ready and
    // permits output reads while disconnected, which cannot expose this bug.
    [Fact]
    public async Task StopDuringTimeoutFeedbackReadDoesNotBecomeACylinderAlarm()
    {
        var physicalIo = new VirtualIoService(new BoltFasteningHardwareSettings().Outputs, new() { TimeoutMilliseconds = 30 })
        { AutoResponseEnabled = false };
        var io = new StartupIo(physicalIo);
        io.Initialize();
        physicalIo.SetInputs((InputIo.ShootingEscapeForward, true), (InputIo.ShootingEscapeBackward, true));
        using var stop = new CancellationTokenSource();
        var reads = 0;
        io.BeforeInputRead = input =>
        {
            // Two reads check completion; the third identifies the missing feedback after timeout.
            if (input == InputIo.ShootingEscapeForward && ++reads == 3)
                stop.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ((IIoService)io)
            .WaitForOutputFeedbackAsync(OutputIo.ShootingEscapeForward, true, stop.Token));
        Assert.True(stop.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchingInputReadCannotCompleteAfterStop(bool alreadyMatched)
    {
        await using var services = CreateServices();
        var io = services.GetRequiredService<StartupIo>();
        var physicalIo = services.GetRequiredService<VirtualIoService>();
        io.Initialize();
        physicalIo.SetInput(InputIo.ShootingEscapeForward, alreadyMatched);
        using var stop = new CancellationTokenSource();
        Task? waiting = null;
        if (!alreadyMatched)
            waiting = ((IIoService)io).WaitForInputAsync(
                InputIo.ShootingEscapeForward, true, stop.Token, requireCurrent: true);
        io.BeforeInputRead = input =>
        {
            if (input == InputIo.ShootingEscapeForward)
            {
                io.BeforeInputRead = null;
                stop.Cancel();
            }
        };
        waiting ??= ((IIoService)io).WaitForInputAsync(
            InputIo.ShootingEscapeForward, true, stop.Token, requireCurrent: true);
        if (!alreadyMatched)
            physicalIo.SetInput(InputIo.ShootingEscapeForward, true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(stop.IsCancellationRequested);
    }

    private sealed class StartupIo : IIoService
    {
        private readonly VirtualIoService _inner;
        public (InputIo Input, bool Value)? PendingInput;
        public bool? ObservedLight;
        public int InputScans;

        public StartupIo(VirtualIoService inner)
        {
            _inner = inner;
        }

        public event Action<Exception>? Faulted;

        public event Action<InputIo, bool>? InputChanged
        {
            add => _inner.InputChanged += value;
            remove => _inner.InputChanged -= value;
        }

        public event Action<OutputIo, bool>? OutputChanged
        {
            add => _inner.OutputChanged += value;
            remove => _inner.OutputChanged -= value;
        }

        public bool IsReady { get; private set; }

        public int TimeoutMilliseconds => _inner.TimeoutMilliseconds;

        public Exception? InitializationError { get; set; }
        public Exception? OutputReadError { get; set; }
        public Exception? InputScanError { get; set; }
        public Action<OutputIo>? BeforeOutputRead { get; set; }
        public Action<InputIo>? BeforeInputRead { get; set; }
        public Action<OutputIo, bool>? BeforeOutputWrite { get; set; }
        public bool FailCheckReady { get; set; }
        public bool AllowWritesWhileUnavailable { get; set; }
        public int ReadsWhileUnavailable { get; private set; }
        public int WritesWhileUnavailable { get; private set; }
        public int Initializations { get; private set; }

        public void Initialize()
        {
            Initializations++;
            if (!FailCheckReady && InitializationError is { } error)
                throw error;
            IsReady = true;
            _inner.Initialize();
        }

        public void CheckReady()
        {
            if (FailCheckReady && InitializationError is { } error)
            {
                IsReady = false;
                throw error;
            }

            _inner.CheckReady();
        }

        public void RefreshInputs()
        {
            Interlocked.Increment(ref InputScans);
            if (InputScanError is { } error)
            {
                Disconnect(error);
                throw error;
            }
            if (PendingInput is { } pending)
            {
                PendingInput = null;
                _inner.SetInput(pending.Input, pending.Value);
            }
        }

        public void Disconnect(Exception error)
        {
            IsReady = false;
            Faulted?.Invoke(error);
        }

        public bool GetInput(InputIo input)
        {
            BeforeInputRead?.Invoke(input);
            if (!IsReady)
            {
                ReadsWhileUnavailable++;
                throw new IOException("Input scan is unavailable; cached inputs are not current feedback.");
            }

            return _inner.GetInput(input);
        }

        public OutputFeedback? GetOutputFeedback(OutputIo output)
        {
            return _inner.GetOutputFeedback(output);
        }

        public bool GetOutput(OutputIo output)
        {
            if (!IsReady)
            {
                ReadsWhileUnavailable++;
                throw new IOException("Simulated AXT_RT_NOT_OPEN during output read.");
            }

            var beforeRead = BeforeOutputRead;
            BeforeOutputRead = null;
            beforeRead?.Invoke(output);
            if (OutputReadError is { } error)
                throw error;
            if (output == OutputIo.MachineLight && ObservedLight is { } light)
                return light;
            return _inner.GetOutput(output);
        }

        public void SetOutput(OutputIo output, bool value)
        {
            if (!IsReady)
            {
                WritesWhileUnavailable++;
                if (!AllowWritesWhileUnavailable)
                    throw new IOException("Output controller is unavailable.");
            }

            BeforeOutputWrite?.Invoke(output, value);
            _inner.SetOutput(output, value);
        }
    }

    public enum TransferFailureStep
    {
        Receive,
        Transfer,
        Discharge,
        NgConveyor,
        ShootBolt,
        PcbSupply,
        BoltFeeder,
    }
}
