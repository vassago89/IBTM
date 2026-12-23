using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using IBTM.BackupPlate;
using IBTM.BoltFastening;
using IBTM.Core;
using IBTM.Device;
using IBTM.Hantas;
using IBTM.Inspection;
using IBTM.Mlcp;
using IBTM.Storage;
using IBTM.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IBTM.Virtual.Tests;
// A plain WPF Application supplies resources/Dispatcher only. Never start IBTM.App.
[CollectionDefinition("WPF UI", DisableParallelization = true)]
public sealed class WpfUiCollection;

[Collection("WPF UI")]
public sealed class UiBindingTests
{
    [Fact]
    public async Task AlarmOutlineInDerivedStylesCanEnterAndExitWithoutNameLookup()
    {
        await VirtualTestSupport.RunOnStaAsync(() =>
        {
            var panel = (StackPanel)XamlReader.Parse("""
                <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <StackPanel.Resources>
                        <ResourceDictionary>
                            <ResourceDictionary.MergedDictionaries>
                                <ResourceDictionary Source="/IBTM;component/UI/AppStyles.xaml"/>
                                <ResourceDictionary Source="/IBTM;component/UI/MachineStyles.xaml"/>
                            </ResourceDictionary.MergedDictionaries>
                            <Style TargetType="Border" BasedOn="{StaticResource AlarmOutlineStyle}">
                                <!-- Supply the application-level brush without creating IBTM.App. -->
                                <Setter Property="BorderBrush" Value="Red"/>
                                <Style.Triggers>
                                    <Trigger Property="Tag" Value="Alarm">
                                        <Setter Property="Visibility" Value="Visible"/>
                                    </Trigger>
                                </Style.Triggers>
                            </Style>
                        </ResourceDictionary>
                    </StackPanel.Resources>
                    <Border Width="200" Height="50"/>
                    <Border Width="200" Height="50"/>
                </StackPanel>
                """);
            var window = new Window
            {
                Content = panel, Width = 400, Height = 200,
                ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
            };
            try
            {
                window.Show();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                // Loaded borders share a derived style, as the production alarm overlays do.
                for (var cycle = 0; cycle < 2; cycle++)
                {
                    foreach (Border border in panel.Children)
                    {
                        Assert.True(border.IsLoaded);
                        Assert.Equal(Visibility.Hidden, border.Visibility);
                        border.Tag = "Alarm";
                        border.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                        Assert.Equal(Visibility.Visible, border.Visibility);
                        Assert.True(border.HasAnimatedProperties);
                        border.Tag = null;
                        border.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                        Assert.Equal(Visibility.Hidden, border.Visibility);
                    }
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task BindingsAndWindowsHandleBackgroundChangesFailuresAndReopening()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(
            () =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                Exception? failure = null;
                app.DispatcherUnhandledException += (_, args) =>
                {
                    failure = args.Exception;
                    args.Handled = true;
                    app.Shutdown();
                };
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(dispatcher));
                _ = dispatcher.BeginInvoke(
                    new Action(
                        async () =>
                        {
                            try
                            {
                                await VerifyWindowsAsync(app);
                            }
                            catch (Exception error)
                            {
                                failure = error;
                            }
                            finally
                            {
                                app.Shutdown();
                            }
                        }));
                app.Run();
                if (failure is null)
                    finished.TrySetResult();
                else
                    finished.TrySetException(failure);
            })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task VerifyIndependentTeachingAsync(IServiceProvider services)
    {
        var units = services.GetRequiredService<UnitSettings>();
        var state = services.GetRequiredService<MachineState>();
        var teaching = services.GetRequiredService<TeachingViewModel>();
        var unrelated = (VirtualMotionService)services.GetRequiredKeyedService<IXyMotion>(
            MotionGroup.PcbSupply);
        var inspection = (VirtualMotionService)services.GetRequiredKeyedService<IXyMotion>(
            MotionGroup.InspectionGantry);
        await inspection.HomeHorizontalAsync(1000);
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        try
        {
            units.PcbSupply = true;
            unrelated.Initialize();
            await unrelated.ResetAsync();
            await unrelated.HomeAsync(MotionAxis.Z, 1000);
            await unrelated.HomeHorizontalAsync(1000);
            var supplySettings = services.GetRequiredService<IBTM.PcbSupply.PcbSupplySettings>();
            supplySettings.TravelZ = supplySettings.HandoffPosition.Z = 10;
            var io = services.GetRequiredService<VirtualIoService>();
            io.SetInput(InputIo.PcbSupplyRotated, false);
            io.SetInput(InputIo.PcbSupplyUnrotated, true);
            // Manual XY buttons remain usable away from the taught travel height.
            var z = typeof(VirtualMotionService).GetField("_z",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            z.SetValue(unrelated, 9d);
            teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
            teaching.Activate();
            var jog = new Button { Command = teaching.JogCommand, CommandParameter = TeachingDirection.XPlus };
            var step = new Button { Command = teaching.StepCommand, CommandParameter = TeachingDirection.XPlus };
            jog.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(TeachingViewModel.IsJogXAllowed)) { Source = teaching });
            step.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(TeachingViewModel.IsStepXPlusAllowed)) { Source = teaching });
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => teaching.Motion.Position.Z == 9 && jog.IsEnabled && step.IsEnabled,
                TimeSpan.FromSeconds(2)));
            z.SetValue(unrelated, 10d);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => jog.IsEnabled && step.IsEnabled, TimeSpan.FromSeconds(2)),
                $"Position={teaching.Motion.Position}; hint={teaching.MotionHint}; busy={state.IsRunning}; "
                + $"predicate={teaching.IsJogXAllowed}");

            teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
            z.SetValue(unrelated, 9d);
            teaching.SelectedTeachingUnit = HardwareArea.PcbSupply;
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => teaching.Motion.Position.Z == 9 && jog.IsEnabled && step.IsEnabled,
                TimeSpan.FromSeconds(2)));
            teaching.Deactivate();
            z.SetValue(unrelated, 10d);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => teaching.Motion.Position.Z == 10, TimeSpan.FromSeconds(2)));
            teaching.Activate();
            Assert.True(jog.IsEnabled);
            Assert.True(step.IsEnabled);

            teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
            unrelated.SetAlarm(MotionAxis.X, true);
            unrelated.SetServo(MotionAxis.X, false);
            state.SetError(MachineAlarm.MotionUnavailable, new IOException("Supply axis alarm."));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => teaching.IsStepXPlusAllowed,
                TimeSpan.FromSeconds(2)),
                $"Motion={teaching.MotionHint}; running={state.IsRunning}; manual={state.ManualMode}; "
                + $"raised={services.GetRequiredService<InspectionStation>().IsRaised}; axes={string.Join(", ", teaching.Motion.Axes.Select(pair => $"{pair.Key}: {pair.Value.State}"))}");
            var before = inspection.Position;
            await teaching.StepCommand.ExecuteAsync(TeachingDirection.XPlus);
            Assert.Equal(before.X + teaching.StepDistance, inspection.Position.X, 3);
            Assert.Equal(MachineAlarm.MotionUnavailable, state.Alarm);

            var monitor = services.GetRequiredService<MotionDiagnosticsViewModel>();
            var axis = monitor.Axes.Single(
                row => row.Group == MotionGroup.InspectionGantry && row.Axis == MotionAxis.X);
            var motionWindow = new MotionDiagnosticsWindow(monitor);
            try
            {
                monitor.Activate();
                await Task.Run(() =>
                {
                    units.Inspection = false;
                    monitor.Refresh();
                });
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => !monitor.View.Contains(axis), TimeSpan.FromSeconds(2)));
                await Task.Run(() =>
                {
                    units.Inspection = true;
                    monitor.Refresh();
                });
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => monitor.View.Contains(axis), TimeSpan.FromSeconds(2)));
                var axisList = ((Grid)motionWindow.Content).Children.OfType<ListBox>().Single();
                var axisView = (Grid)axisList.ItemTemplate.LoadContent();
                axisView.DataContext = axis;
                var buttons = axisView.Children.OfType<Grid>().Single().Children.OfType<Button>().ToArray();
                await Dispatcher.Yield(DispatcherPriority.DataBind);
                Assert.Same(axis.ToggleServoCommand, buttons[0].Command);
                Assert.Same(axis.HomeCommand, buttons[1].Command);
                Assert.All(buttons, button => Assert.Null(button.CommandParameter));
            }
            finally
            {
                motionWindow.Close();
            }
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => axis.IsHomeAllowed, TimeSpan.FromSeconds(2)));
            await axis.HomeCommand.ExecuteAsync(null);
            Assert.True(inspection.GetAxisState(MotionAxis.X).Homed);
            Assert.Equal(MachineAlarm.MotionUnavailable, state.Alarm);

            inspection.SetServo(MotionAxis.X, false);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => !jog.IsEnabled && !step.IsEnabled, TimeSpan.FromSeconds(2)));
            teaching.SelectedPoint = teaching.FilteredPoints.Single(
                point => point.Position.Target == TeachingTarget.InspectionWaiting);
            var taughtPoint = teaching.SelectedPoint;
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => !teaching.IsStepXPlusAllowed,
                TimeSpan.FromSeconds(2)));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => teaching.IsTeachCurrentPositionAllowed,
                TimeSpan.FromSeconds(2)));
            Assert.False(teaching.IsStepXPlusAllowed);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Equal(inspection.Position.X, taughtPoint.Coordinates!.X, 3);
            Assert.True(teaching.IsToggleLiveViewAllowed);
        }
        finally
        {
            teaching.Deactivate();
            units.PcbSupply = false;
            unrelated.SetAlarm(MotionAxis.X, false);
            unrelated.SetServo(MotionAxis.X, true);
            inspection.SetServo(MotionAxis.X, true);
            state.ClearError();
        }
    }

    private static async Task VerifyWindowsAsync(Application app)
    {
        foreach (var resource in new[] { "AppStyles", "MachineStyles", "WorkpieceStyles", "IoWindowStyles" })
            app.Resources.MergedDictionaries.Add(
                new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/IBTM;component/UI/{resource}.xaml"),
                });
        var originalLanguage = UiText.Culture.Name == "ko" ? UiLanguage.Korean : UiLanguage.English;
        try
        {
            UiText.Apply(UiLanguage.Korean);
            var selector = new ComboBox();
            selector.ItemsSource = new object[] { "Settings", FasteningHead.Pickup };
            foreach (var item in selector.ItemsSource)
            {
                selector.SelectedItem = item;
                selector.ApplyTemplate();
                var presenter = new ContentPresenter
                {
                    Resources = selector.Resources,
                    Content = selector.SelectionBoxItem,
                    ContentTemplate = selector.SelectionBoxItemTemplate,
                };
                presenter.ApplyTemplate();
                presenter.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                var text = (TextBlock)VisualTreeHelper.GetChild(presenter, 0);
                Assert.Equal(item is string ? "Settings" : "픽업", text.Text);
            }
        }
        finally
        {
            UiText.Apply(originalLanguage);
        }
        await VerifyLogBindingsAsync();
        await using var services = new ServiceCollection().AddSingleton(_ => VirtualTestSupport.OpenMachineStore())
            .AddVirtualApplication(
                new MachineSettings
                {
                    Units = new()
                    {
                        MainConveyor = true,
                        NgConveyor = true,
                        PcbSupply = false,
                        PcbPlacement = false,
                        BoltFastening = false,
                        Inspection = true,
                        PickupBoltFeeder = false,
                        ShootingBoltFeeder = false,
                    },
                })
            .AddSingleton<ILightController>(new TestLight())
            .BuildServiceProvider();
        var machine = services.GetRequiredService<MachineController>();
        var state = services.GetRequiredService<MachineState>();
        var io = services.GetRequiredService<VirtualIoService>();
        var signals = services.GetRequiredService<IoSignals>();
        await machine.InitializeAsync();
        var main = services.GetRequiredService<MainViewModel>();
        var manual = services.GetRequiredService<ManualHardwareViewModel>();
        var log = services.GetRequiredService<ApplicationLog>();
        var notifications = new List<int>();
        var uiThread = Environment.CurrentManagedThreadId;
        var openButton = new Button { Command = main.OpenOutputsCommand };
        OutputWindow? window = null;
        try
        {
            var resetButton = new Button { Command = main.Operation.ResetCommand };
            io.SetInput(InputIo.EmergencyStop1Pressed, true);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => io.GetOutput(OutputIo.Buzzer), TimeSpan.FromSeconds(2)));
            Assert.False(machine.IsResetAllowed);
            Assert.True(resetButton.IsEnabled);
            await main.Operation.ResetCommand.ExecuteAsync(null);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => !io.GetOutput(OutputIo.Buzzer), TimeSpan.FromSeconds(2)));
            Assert.Equal(MachineAlarm.EmergencyStop, state.Alarm);
            Assert.True(io.GetOutput(OutputIo.TowerLampRed));
            io.SetInput(InputIo.EmergencyStop1Pressed, false);
            // The virtual safety relay, like the equipment, restores contactor power on hardware RESET.
            io.SetInput(InputIo.ResetButton, true);
            Assert.True(resetButton.IsEnabled);
            await main.Operation.ResetCommand.ExecuteAsync(null);
            io.SetInput(InputIo.ResetButton, false);
            using (services.GetRequiredService<OperationCancellation>().Link())
            {
                Assert.False(machine.IsResetAllowed);
                Assert.True(resetButton.IsEnabled);
                await main.Operation.ResetCommand.ExecuteAsync(null);
            }

            await VerifyIndependentTeachingAsync(services);
            io.AutoResponseEnabled = false;
            var editor = main.RecipeEditor;
            editor.Name = "MVVM recipe selection";
            Assert.True(await editor.SaveAsync());
            Assert.Null(editor.Error);
            var recipeSelector = new ComboBox { ItemsSource = editor.Recipes };
            recipeSelector.SetBinding(
                System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
                new Binding(nameof(MainViewModel.SelectedRecipeName)) { Source = main, Mode = BindingMode.TwoWay });
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await editor.NewCommand.ExecuteAsync(null);
                Assert.True(main.RecipeEditingEnabled);
                recipeSelector.SetCurrentValue(
                    System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
                    "MVVM recipe selection");
                await (editor.LoadCommand.ExecutionTask ?? Task.CompletedTask);
                Assert.Null(editor.Error);
                Assert.Equal("MVVM recipe selection", editor.ActiveName);
                Assert.Null(recipeSelector.SelectedItem);
            }

            await VerifyBackgroundDisplayBindingsAsync(services);
            const OutputIo output = OutputIo.MainConveyorRun;
            for (var reopen = 0; reopen < 2; reopen++)
            {
                Assert.True(openButton.IsEnabled);
                window = new OutputWindow(new OutputViewModel(signals, machine));
                if (reopen == 0)
                    await VerifyDirectBindingsAsync(services, window);
                var row = ((OutputViewModel)window.DataContext).Rows.Single(candidate => candidate.Io.Signal == output);
                var manualRow = manual.Conveyors.Single(candidate => candidate.Io.Signal == output);
                // These are real WPF command subscribers with the production bindings.
                var outputButton = BindOutputRow(window, row).Button;
                var manualStop = new Button { DataContext = manualRow };
                manualStop.SetBinding(
                    Button.CommandProperty,
                    new Binding(nameof(ManualConveyorRow.StopCommand)));
                row.ToggleCommand.CanExecuteChanged += (_, _) => notifications.Add(
                    Environment.CurrentManagedThreadId);
                row.PropertyChanged += (_, _) => notifications.Add(Environment.CurrentManagedThreadId);
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();
                Assert.True(
                    await VirtualTestSupport.WaitUntilAsync(
                        () => outputButton.IsEnabled,
                        TimeSpan.FromSeconds(2)));

                outputButton.Command.Execute(null);
                Assert.True(
                    await VirtualTestSupport.WaitUntilAsync(
                        () => io.GetOutput(output)
                            && (string?)outputButton.Content == "OFF"
                            && manualStop.IsEnabled,
                        TimeSpan.FromSeconds(2)));
                Assert.True(openButton.IsEnabled);

                if (reopen == 0)
                    outputButton.Command.Execute(null);
                else
                    manualStop.Command.Execute(null);
                Assert.True(
                    await VirtualTestSupport.WaitUntilAsync(
                        () => !io.GetOutput(output)
                            && (string?)outputButton.Content == "ON"
                            && outputButton.IsEnabled,
                        TimeSpan.FromSeconds(2)));
                Assert.True(manualStop.IsEnabled); // STOP is always callable, even after OFF.
                Assert.Same(row.ToggleCommand, outputButton.Command);
                // Also exercise background DI/DO notifications after OFF. Neither may
                // invoke a command subscriber on the acquisition thread.
                await Task.Run(
                    () => io.SetOutput(OutputIo.MachineLight, !io.GetOutput(OutputIo.MachineLight)));
                var feedback = BindOutputRow(
                    window,
                    ((OutputViewModel)window.DataContext).Rows.Single(candidate => candidate.Io.Signal == OutputIo.PcbPlacementStopperUp)).Feedback;
                await Task.Run(
                    () =>
                    {
                        io.SetInput(InputIo.PcbPlacementStopperUp, true);
                        io.SetInput(InputIo.PcbPlacementStopperDown, true);
                    });
                Assert.True(
                    await VirtualTestSupport.WaitUntilAsync(
                        () => feedback.Text == UiText.Get("Input conflict"),
                        TimeSpan.FromSeconds(2)));
                await Task.Run(() => io.SetInput(InputIo.PcbPlacementStopperUp, false));
                state.Refresh();
                Assert.True(
                    await VirtualTestSupport.WaitUntilAsync(
                        () => state.Available,
                        TimeSpan.FromSeconds(2)));
                Assert.True(state.Available);
                Assert.True(openButton.IsEnabled);
                Assert.False(closed.Task.IsCompleted); // OFF must not close OUTPUTS.
                row.ToggleCommand.Execute(null);
                Assert.True(io.GetOutput(output));
                window.Close();
                Assert.True(closed.Task.IsCompleted);
                Assert.True(io.GetOutput(output)); // Closing the view is not a STOP command.
                window = null;
                await ((IAsyncRelayCommand)manualStop.Command).ExecuteAsync(null);
                Assert.False(io.GetOutput(output));
            }

            await main.NavigateCommand.ExecuteAsync(AppPage.ManualHardware);
            Assert.Equal(AppPage.ManualHardware, main.SelectedPage);
            var conveyor = manual.Conveyors.Single(row => row.Io.Signal == output);
            var manualRun = conveyor.RunCommand.ExecuteAsync(null);
            Assert.True(io.GetOutput(output));
            await main.NavigateCommand.ExecuteAsync(AppPage.Operation);
            Assert.Equal(AppPage.Operation, main.SelectedPage);
            Assert.True(io.GetOutput(output));
            Assert.False(manualRun.IsCompleted);
            await main.NavigateCommand.ExecuteAsync(AppPage.ManualHardware);
            Assert.Equal(AppPage.ManualHardware, main.SelectedPage);
            Assert.True(io.GetOutput(output));
            conveyor.StopCommand.Execute(null);
            await manualRun.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(io.GetOutput(output));

            Assert.All(notifications, id => Assert.Equal(uiThread, id));
            Assert.DoesNotContain(
                log.Snapshot(),
                entry => entry.Message.Contains("Display worker stopped"));

            var owner = new Window { ShowInTaskbar = false, Opacity = 0 };
            var child = new Window { ShowInTaskbar = false, Opacity = 0 };
            var windows = services.GetRequiredService<DiagnosticWindowManager>();
            CancelEventHandler failClose = (_, _) => throw new InvalidOperationException("Child close failed");
            try
            {
                owner.Show();
                child.Owner = owner;
                child.Closing += failClose;
                windows.Owner = owner;
                io.SetOutput(output, true);

                Assert.False(await main.TryCloseAsync());
                Assert.Contains("Child close failed", main.CloseError);
                Assert.False(main.IsClosing);
                Assert.False(io.GetOutput(output));
            }
            finally
            {
                child.Closing -= failClose;
                windows.Owner = null;
                owner.Close();
            }
        }
        finally
        {
            if (window is not null)
            {
                window.Close();
            }

            Assert.True(await main.TryCloseAsync(), main.CloseError);
        }
    }

    private static async Task VerifyBackgroundDisplayBindingsAsync(ServiceProvider services)
    {
        var machine = services.GetRequiredService<MachineController>();
        var io = services.GetRequiredService<VirtualIoService>();
        var input = new InputWindow(new InputViewModel(services.GetRequiredService<IoSignals>()));
        var response = new CheckBox();
        response.SetBinding(
            System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            new Binding("Signals.Inputs[MainConveyorEntryCarrierDetected].IsOn")
            { Source = input.DataContext, Mode = BindingMode.OneWay });
        try
        {
            await Task.Run(() => io.SetInput(InputIo.MainConveyorEntryCarrierDetected, true));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => response.IsChecked == true,
                TimeSpan.FromSeconds(2)));
            await Task.Run(() => io.SetInput(InputIo.MainConveyorEntryCarrierDetected, false));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => response.IsChecked == false,
                TimeSpan.FromSeconds(2)));
        }
        finally
        {
            input.Close();
        }

        var settingsModel = services.GetRequiredService<SettingsViewModel>();
        var settingsView = new SettingsView { DataContext = settingsModel };
        var settingsWindow = new Window { Content = settingsView, Width = 1600, Height = 900,
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        var originalTimeout = settingsModel.Settings.Options.TimeoutMilliseconds;
        var originalLanguage = settingsModel.Settings.Options.Language;
        var originalResolution = settingsModel.Settings.InspectionGantry.CameraResolution;
        var originalFiducialExclusion = settingsModel.Settings.InspectionGantry.ExcludeFiducialFromNg;
        try
        {
            settingsWindow.Show();
            var excludeFiducial = (CheckBox)settingsView.FindName("ExcludeFiducialFromNgInput");
            excludeFiducial.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, !originalFiducialExclusion);
            Assert.Equal(!originalFiducialExclusion, settingsModel.Settings.InspectionGantry.ExcludeFiducialFromNg);
            var timeout = (TextBox)settingsView.FindName("IoTimeoutInput");
            var save = (Button)settingsView.FindName("SaveSettingsButton");
            var language = (ComboBox)settingsView.FindName("LanguageSelector");
            language.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, UiLanguage.Korean);
            Assert.Equal(UiLanguage.Korean, settingsModel.Settings.Options.Language);
            language.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, originalLanguage);
            Assert.True(save.IsEnabled);
            timeout.Text = "invalid";
            timeout.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.True(Validation.GetHasError(timeout));
            Assert.True(Validation.GetHasError(settingsView));
            Assert.False(save.IsEnabled);
            Assert.Equal(originalTimeout, settingsModel.Settings.Options.TimeoutMilliseconds);
            timeout.Text = "1.25";
            timeout.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.False(Validation.GetHasError(settingsView));
            Assert.True(save.IsEnabled);
            Assert.Equal(1250, settingsModel.Settings.Options.TimeoutMilliseconds);
            var resolution = (TextBox)settingsView.FindName("CameraResolutionInput");
            resolution.Text = "-0.01";
            resolution.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.True(Validation.GetHasError(resolution));
            Assert.False(save.IsEnabled);
            Assert.Equal(originalResolution, settingsModel.Settings.InspectionGantry.CameraResolution);
            resolution.Text = "0.0125";
            resolution.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.False(Validation.GetHasError(settingsView));
            Assert.True(save.IsEnabled);
            Assert.Equal(0.0125, settingsModel.Settings.InspectionGantry.CameraResolution);

            foreach (var startAfterHeadDown in new[] { true, false })
            {
                var tabs = ((Grid)settingsView.Content).Children.OfType<TabControl>().Single();
                tabs.SelectedItem = tabs.Items.Cast<TabItem>().Single(tab => Equals(tab.Header, UiText.Get("Fastening")));
                await Dispatcher.Yield(DispatcherPriority.DataBind);
                var start = (CheckBox)settingsView.FindName("PickupPreliminaryStartAfterHeadDownInput");
                var keepHeadUp = (CheckBox)settingsView.FindName("PickupPreliminaryKeepHeadUpInput");
                var finalOnly = (CheckBox)settingsView.FindName("PickupFinalResultOnlyInput");
                var accept335 = (CheckBox)settingsView.FindName("AcceptTorqueError335Input");
                var stopZ = (CheckBox)settingsView.FindName("StopZFeedOnCompletionInput");
                Assert.Equal(!startAfterHeadDown, start.IsChecked);
                Assert.Equal(!startAfterHeadDown, keepHeadUp.IsChecked);
                Assert.Equal(!startAfterHeadDown, finalOnly.IsChecked);
                Assert.Equal(!startAfterHeadDown, accept335.IsChecked);
                Assert.Equal(startAfterHeadDown, stopZ.IsChecked);
                keepHeadUp.SetCurrentValue(CheckBox.IsCheckedProperty, startAfterHeadDown);
                await Dispatcher.Yield(DispatcherPriority.DataBind);
                Assert.Equal(UiText.Get(startAfterHeadDown ? "Start IPM pre-tightening at start Z"
                    : "Start IPM pre-tightening after head down"), start.Content);
                start.SetCurrentValue(CheckBox.IsCheckedProperty, startAfterHeadDown);
                finalOnly.SetCurrentValue(CheckBox.IsCheckedProperty, startAfterHeadDown);
                accept335.SetCurrentValue(CheckBox.IsCheckedProperty, startAfterHeadDown);
                stopZ.SetCurrentValue(CheckBox.IsCheckedProperty, !startAfterHeadDown);
                var saveButton = (Button)settingsView.FindName("SaveSettingsButton");
                Assert.True(saveButton.IsEnabled);
                await ((IAsyncRelayCommand)saveButton.Command).ExecuteAsync(null);
                var saved = services.GetRequiredService<MachineStore>().LoadSettings().Get<BoltFasteningSettings>();
                Assert.Equal(startAfterHeadDown, saved.PickupPreliminaryStartAfterHeadDown);
                Assert.Equal(startAfterHeadDown, saved.PickupPreliminaryKeepHeadUp);
                Assert.Equal(startAfterHeadDown, saved.PickupFinalResultOnly);
                Assert.Equal(startAfterHeadDown, saved.AcceptTorqueError335AtOrAboveTarget);
                Assert.Equal(!startAfterHeadDown, saved.StopZFeedOnCompletion);
                settingsView = new SettingsView { DataContext = settingsModel };
                settingsWindow.Content = settingsView;
            }
        }
        finally
        {
            settingsModel.Settings.Options.TimeoutMilliseconds = originalTimeout;
            settingsModel.Settings.Options.Language = originalLanguage;
            settingsModel.Settings.InspectionGantry.CameraResolution = originalResolution;
            settingsModel.Settings.InspectionGantry.ExcludeFiducialFromNg = originalFiducialExclusion;
            settingsWindow.Close();
        }

        var operation = services.GetRequiredService<OperationViewModel>();
        operation.Activate();
        var operationView = new OperationView { DataContext = operation };
        operationView.Measure(new Size(1600, 900));
        operationView.Arrange(new Rect(0, 0, 1600, 900));
        operationView.UpdateLayout();

        foreach (var (diagram, station) in new (UserControl, BackupPlateStation)[]
        {
            (new PcbTransferDiagram(), operation.Placement.Station),
            (new BoltFasteningDiagram(), operation.Fastening.Station),
            (new InspectionStationDiagram(), operation.Inspection.Station),
        })
        {
            diagram.DataContext = operation;
            var cycleTime = (TextBlock)diagram.FindName("CycleTime");
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.Equal("CT —", cycleTime.Text);
            var job = station.CurrentJob;
            station.Restart(job);
            await Task.Run(() => station.Complete(job, TimeSpan.FromSeconds(12.3)));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => cycleTime.Text == "CT 12.3 s", TimeSpan.FromSeconds(2)));
            station.Restart(job);
            await Task.Run(() => station.Complete(job));
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.Equal("CT 12.3 s", cycleTime.Text);
            station.Restart(job);
        }

        var placementEnabled = operation.Units.PcbPlacement;
        operation.Units.PcbPlacement = true;
        io.SetInput(InputIo.PcbPlacementVacuumDetected, true);
        var reviewLanguage = UiText.Culture.Name == "ko" ? UiLanguage.Korean : UiLanguage.English;
        UiText.Apply(UiLanguage.Korean);
        var review = new StartConfirmationWindow(operation) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        try
        {
            await operation.CheckStartCommand.ExecuteAsync(null);
            review.Show();
            await review.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (operation.CheckStartCommand.ExecutionTask is { } checking)
                await checking;
            review.Measure(new Size(1800, 960));
            review.Arrange(new Rect(0, 0, 1800, 960));
            review.UpdateLayout();
            await review.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
            Assert.Equal(StartCheckState.MaterialRemaining, machine.StartChecks[StartArea.Placement]);
            Assert.False(((Button)review.FindName("ConfirmButton")).IsEnabled);

            operation.SelectStartAreaCommand.Execute(StartArea.Supply);
            await review.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
            var rotateAndRelease = (Button)review.FindName("RotateAndReleaseGripperButton");
            Assert.Equal(Visibility.Visible, rotateAndRelease.Visibility);
            Assert.Same(operation.PrepareStartAreaCommand, rotateAndRelease.Command);
            Assert.Equal(StartPreparationAction.RotateAndReleaseGripper, rotateAndRelease.CommandParameter);
            Assert.True(BindingOperations.IsDataBound(rotateAndRelease, UIElement.IsEnabledProperty));
            Assert.False(rotateAndRelease.IsEnabled);

            operation.SelectStartAreaCommand.Execute(StartArea.Station2);
            await review.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
            Assert.Equal(Visibility.Collapsed, rotateAndRelease.Visibility);
            Assert.Same(services.GetRequiredService<BoltFasteningStation>().Station, operation.StartStation);
            Assert.Equal(StartArea.Station2, ((ComboBox)review.FindName("StartAreaSelector")).SelectedItem);
            var resumeConfirmation = (CheckBox)review.FindName("ConfirmFasteningResume");
            Assert.False(resumeConfirmation.IsChecked);
            operation.IsFasteningResumeConfirmed = true;
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.True(resumeConfirmation.IsChecked);
            await operation.CheckStartCommand.ExecuteAsync(null);
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.False(resumeConfirmation.IsChecked);
            var previousCarrier = io.GetInput(InputIo.BoltFasteningHeatSink1Present);
            var previousSecondCarrier = io.GetInput(InputIo.BoltFasteningHeatSink2Present);
            var layout = operation.Recipes.Current.Pcb;
            var originalBolts = layout.BoltPoints.ToArray();
            var fasteningEnabled = operation.Units.BoltFastening;
            try
            {
                operation.Units.BoltFastening = true;
                layout.BoltPoints = [new(), new() { Name = "PCB 1" }];
                io.SetInput(InputIo.BoltFasteningHeatSink1Present, true);
                await operation.CheckStartCommand.ExecuteAsync(null);
                ((TabControl)review.FindName("ReviewTabs")).SelectedIndex = 1;
                var completeWork = (Button)review.FindName("CompleteWorkButton");
                var clearWork = (Button)review.FindName("ClearWorkButton");
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => completeWork.IsEnabled && clearWork.IsEnabled, TimeSpan.FromSeconds(2)));
                var boltList = (ListBox)review.FindName("FasteningBoltList");
                var selected = operation.FasteningResumeBolts[1];
                boltList.SelectedItem = selected;
                await operation.CheckStartCommand.ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.Same(selected, boltList.SelectedItem);
                layout.BoltPoints = [layout.BoltPoints[1]];
                await operation.CheckStartCommand.ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.Same(Assert.Single(boltList.Items.Cast<FasteningResumeRow>()), boltList.SelectedItem);
                Assert.Same(boltList.SelectedItem, operation.SelectedFasteningResumeBolt);

                var firstBolt = layout.BoltPoints.Single();
                var secondBolt = new BoltPoint { HeatSink = HeatSinkSlot.HeatSink2, Name = firstBolt.Name };
                layout.BoltPoints.Add(secondBolt);
                io.SetInput(InputIo.BoltFasteningHeatSink2Present, true);
                var firstPcb = operation.Fastening.Station.GetAssembly(firstBolt.HeatSink);
                var secondPcb = operation.Fastening.Station.GetAssembly(secondBolt.HeatSink);
                var interrupted = new BoltResult(false, null, BoltResultSource.Interrupted);
                var firstResult = firstPcb.RecordBolt(firstBolt.Head, firstBolt.Id, interrupted);
                var secondResult = secondPcb.RecordBolt(secondBolt.Head, secondBolt.Id, interrupted);
                operation.SelectStartAreaCommand.Execute(StartArea.Placement);
                await operation.CheckStartCommand.ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                var warnings = (ItemsControl)review.FindName("StartBlockList");
                var boltWarnings = warnings.Items.Cast<StartBlockNotice>().Where(item => item.BoltId.HasValue).ToArray();
                Assert.Equal(2, boltWarnings.Length);
                var warning = Assert.Single(boltWarnings, item => item.BoltId == secondBolt.Id);
                Assert.Contains($"{UiText.Get(secondBolt.HeatSink)} · {secondBolt.Name}", warning.Text);
                var presenter = (ContentPresenter)warnings.ItemContainerGenerator.ContainerFromItem(warning);
                var link = (TextBlock)warnings.ItemTemplate.FindName("AreaLink", presenter);
                ((Hyperlink)link.Inlines.FirstInline!).RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.Equal(StartArea.Station2, operation.SelectedStartArea);
                Assert.Equal(1, ((TabControl)review.FindName("ReviewTabs")).SelectedIndex);
                Assert.Equal(secondBolt.Id, Assert.IsType<FasteningResumeRow>(boltList.SelectedItem).BoltId);
                Assert.Same(firstResult, firstPcb.ShootingBoltResults[firstBolt.Id]);
                Assert.Same(secondResult, secondPcb.ShootingBoltResults[secondBolt.Id]);
                firstPcb.ChangeBoltResult(firstBolt.Head, firstBolt.Id, null);
                secondPcb.ChangeBoltResult(secondBolt.Head, secondBolt.Id, null);
                io.SetInput(InputIo.BoltFasteningHeatSink2Present, false);
                io.SetInput(InputIo.BoltFasteningHeatSink1Present, false);
                await review.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                Assert.False(((Button)review.FindName("CompleteWorkButton")).IsEnabled);
                Assert.False(((Button)review.FindName("ClearWorkButton")).IsEnabled);
            }
            finally
            {
                layout.BoltPoints = [.. originalBolts];
                operation.Units.BoltFastening = fasteningEnabled;
                io.SetInput(InputIo.BoltFasteningHeatSink1Present, previousCarrier);
                io.SetInput(InputIo.BoltFasteningHeatSink2Present, previousSecondCarrier);
            }
            operation.SelectStartAreaCommand.Execute(StartArea.Placement);
            await review.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Assert.Null(operation.StartStation);
            Assert.False(((Button)review.FindName("CompleteWorkButton")).IsEnabled);
            Assert.False(((Button)review.FindName("ClearWorkButton")).IsEnabled);
            Assert.Equal(StartCheckState.MaterialRemaining, operation.StartMaterialState);
            Assert.Equal(UiText.Get("Check placement conditions"), ((TextBlock)review.FindName("SelectedMaterialState")).Text);
            io.SetInput(InputIo.PcbPlacementVacuumDetected, false);
            Assert.Equal(StartCheckState.Empty, machine.StartChecks[StartArea.Placement]);
            await review.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Assert.Equal(UiText.Get(StartCheckState.Empty), ((TextBlock)review.FindName("SelectedMaterialState")).Text);
        }
        finally
        {
            review.Close();
            UiText.Apply(reviewLanguage);
            io.SetInput(InputIo.PcbPlacementVacuumDetected, false);
            operation.Units.PcbPlacement = placementEnabled;
        }

        var hiddenReview = new Style(typeof(StartConfirmationWindow));
        hiddenReview.Setters.Add(new Setter(Window.ShowActivatedProperty, false));
        hiddenReview.Setters.Add(new Setter(UIElement.OpacityProperty, 0d));
        Application.Current.Resources[typeof(StartConfirmationWindow)] = hiddenReview;
        try
        {
            var reviewing = operation.StartCommand.ExecuteAsync(null);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => Application.Current.Windows.OfType<StartConfirmationWindow>().Any(), TimeSpan.FromSeconds(2)));
            Assert.True(operation.StartCommand.IsRunning);
            Assert.False(services.GetRequiredService<MachineState>().AutomaticRunning);
            operation.StartCommand.Cancel();
            await reviewing;
            Assert.Empty(Application.Current.Windows.OfType<StartConfirmationWindow>());
            Assert.False(services.GetRequiredService<MachineState>().AutomaticRunning);

            // Exercise the final START through the same modal window and command bindings as production.
            var startSettings = MachineTestSupport.FlowSettings();
            startSettings.Units = MachineTestSupport.EnableOnly(MachineTestSupport.MachineUnit.MainConveyor);
            startSettings.Units.PcbSupply = true;
            startSettings.Units.PcbPlacement = true;
            startSettings.Options.TimeoutMilliseconds = 300;
            await using var startServices = MachineTestSupport.CreateServices(startSettings);
            var startMachine = startServices.GetRequiredService<MachineController>();
            var startState = startServices.GetRequiredService<MachineState>();
            var startIo = startServices.GetRequiredService<VirtualIoService>();
            var startOperation = startServices.GetRequiredService<OperationViewModel>();
            await startMachine.InitializeAsync();
            try
            {
                await startMachine.HomeAsync(CancellationToken.None);
                var starting = startOperation.StartCommand.ExecuteAsync(null);
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => startOperation.IsStartReviewAllowed && !startOperation.CheckStartCommand.IsRunning
                        && Application.Current.Windows.OfType<StartConfirmationWindow>().Any(window => window.IsLoaded),
                    TimeSpan.FromSeconds(2)));
                var startWindow = Application.Current.Windows.OfType<StartConfirmationWindow>().Single();
                var confirm = (Button)startWindow.FindName("ConfirmButton");
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.True(confirm.IsEnabled);
                Assert.Same(startOperation.ConfirmStartCommand, confirm.Command);

                var blocks = (ItemsControl)startWindow.FindName("StartBlockList");
                startIo.SetInputs((InputIo.AutoMode, false), (InputIo.Door5Open, false));
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                var doorNotice = blocks.Items.Cast<StartBlockNotice>().First();
                Assert.Equal($"{UiText.Get("DOOR 5")} · {UiText.Get("Close doors")}", doorNotice.Text);
                Assert.False(confirm.IsEnabled);
                startIo.SetInput(InputIo.Door5Open, true);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.DoesNotContain(doorNotice, blocks.Items.Cast<StartBlockNotice>());
                Assert.Equal(UiText.Get("Servo main power is off. Press RESET on the machine panel."),
                    blocks.Items.Cast<StartBlockNotice>().First().Text);
                startIo.SetInput(InputIo.ResetButton, true);
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => confirm.IsEnabled && !startMachine.IsResetting, TimeSpan.FromSeconds(2)));
                startIo.SetInput(InputIo.ResetButton, false);
                Assert.Empty(blocks.Items);
                startIo.SetInput(InputIo.AutoMode, true);

                // The displayed check is still clear, but final START now finds an unfinished carrier.
                startIo.SetInput(InputIo.PcbPlacementHeatSink1Present, true);
                await ((IAsyncRelayCommand)confirm.Command).ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.True(startWindow.IsVisible);
                Assert.False(startState.AutomaticRunning);
                Assert.Equal(StartBlockReason.UnfinishedCarrier, startMachine.StartBlock);
                Assert.Equal(StartCheckState.UnfinishedCarrier, startMachine.StartChecks[StartArea.Station1]);
                Assert.False(confirm.IsEnabled);
                Assert.False(starting.IsCompleted);
                var notice = Assert.Single(blocks.Items.Cast<StartBlockNotice>(), item => item.Area == StartArea.Station1);
                Assert.Equal(UiText.Get("S1: record placed PCBs or rework all if none are placed"), notice.Text);
                var container = (ContentPresenter)blocks.ItemContainerGenerator.ContainerFromItem(notice);
                var linkText = (TextBlock)blocks.ItemTemplate.FindName("AreaLink", container);
                ((Hyperlink)linkText.Inlines.FirstInline!).RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
                Assert.Equal(StartArea.Station1, startOperation.SelectedStartArea);
                Assert.False(confirm.IsEnabled);
                Assert.DoesNotContain(StartArea.PickupHead,
                    ((ComboBox)startWindow.FindName("StartAreaSelector")).Items.Cast<StartArea>());

                startIo.SetInput(InputIo.PcbPlacementHeatSink1Present, false);
                await Dispatcher.Yield(DispatcherPriority.DataBind);
                Assert.Empty(blocks.Items);
                Assert.True(confirm.IsEnabled);
                // A cylinder failing during START preparation must also leave the review open.
                startIo.AutoResponseEnabled = false;
                startIo.SetInputs((InputIo.PcbPlacementBackupPlateUp, true), (InputIo.PcbPlacementBackupPlateDown, false));
                await ((IAsyncRelayCommand)confirm.Command).ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.True(startWindow.IsVisible);
                Assert.False(startState.AutomaticRunning);
                Assert.True(startState.IsError);
                Assert.False(string.IsNullOrWhiteSpace(startOperation.AlarmMessage));
                Assert.Equal(startOperation.AlarmMessage, ((TextBlock)startWindow.FindName("StartAlarmMessage")).Text);
                Assert.False(confirm.IsEnabled);

                // Recover from the same review, without closing it or starting production.
                var reset = (Button)startWindow.FindName("ResetButton");
                Assert.Same(startOperation.ResetCommand, reset.Command);
                Assert.True(reset.IsEnabled);
                await ((IAsyncRelayCommand)reset.Command).ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.True(startWindow.IsVisible);
                Assert.False(startState.IsError);
                Assert.Null(startOperation.ResetError);
                Assert.False(startState.AutomaticRunning);
                Assert.False(starting.IsCompleted);

                startIo.SetInputs((InputIo.PcbPlacementBackupPlateUp, true), (InputIo.PcbPlacementBackupPlateDown, false));
                await startOperation.CheckStartCommand.ExecuteAsync(null);
                var preparing = ((IAsyncRelayCommand)confirm.Command).ExecuteAsync(null);
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => startState.IsRunning, TimeSpan.FromSeconds(1)));
                Assert.False(startState.AutomaticRunning);
                startWindow.Close();
                await starting.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(preparing.IsCompleted);
                Assert.False(startState.AutomaticRunning);
                Assert.Empty(Application.Current.Windows.OfType<StartConfirmationWindow>());

                // A stop before handoff leaves the PCB held and the supply head rotated.
                var supply = startOperation.Supply;
                var handoff = startSettings.PcbSupply.HandoffPosition;
                var supplyMotion = (VirtualMotionService)supply.Motion.Feedback;
                supplyMotion.SetAxisPosition(MotionAxis.X, handoff.X - 10, homed: true);
                supplyMotion.SetAxisPosition(MotionAxis.Z, startSettings.PcbSupply.TravelZ + 5, homed: true);
                startIo.SetOutput(OutputIo.PcbSupplyRotate, true);
                startIo.SetOutput(OutputIo.PcbSupplyGripperClosed, true);
                startIo.SetOutput(OutputIo.PcbSupplyIpmFixerForward, true);
                startIo.SetInputs((InputIo.PcbPlacementBackupPlateUp, false), (InputIo.PcbPlacementBackupPlateDown, true),
                    (InputIo.PcbSupplyPcbDetected, true),
                    (InputIo.PcbSupplyGripperClosed, true), (InputIo.PcbSupplyGripperOpen, false),
                    (InputIo.PcbSupplyRotated, true), (InputIo.PcbSupplyUnrotated, false));
                starting = startOperation.StartCommand.ExecuteAsync(null);
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => startOperation.IsStartReviewAllowed && !startOperation.CheckStartCommand.IsRunning
                        && Application.Current.Windows.OfType<StartConfirmationWindow>().Any(window => window.IsLoaded),
                    TimeSpan.FromSeconds(2)));
                startWindow = Application.Current.Windows.OfType<StartConfirmationWindow>().Single();
                confirm = (Button)startWindow.FindName("ConfirmButton");
                Assert.Equal(StartCheckState.HandoffReady, startMachine.StartChecks[StartArea.Supply]);
                Assert.True(confirm.IsEnabled);
                startOperation.SelectStartAreaCommand.Execute(StartArea.Supply);
                var supplyStatus = (TextBlock)startWindow.FindName("SelectedMaterialState");
                startIo.SetInput(InputIo.PcbSupplyRotated, false);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.False(confirm.IsEnabled);
                Assert.Equal(UiText.Get("Check PCB handoff conditions"), supplyStatus.Text);
                Assert.Equal(UiText.Get("Supply: check the rotated and unrotated sensors. Exactly one must be ON."),
                    Assert.Single(startOperation.StartBlockMessages).Text);
                startIo.SetInput(InputIo.PcbSupplyRotated, true);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.True(confirm.IsEnabled);
                Assert.Equal(UiText.Get(StartCheckState.HandoffReady), supplyStatus.Text);
                Assert.Empty(startOperation.StartBlockMessages);
                Assert.False(VirtualTestSupport.IsAt(supplyMotion, handoff));
                startIo.AutoResponseEnabled = true;
                confirm.Command.Execute(null);
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => startState.AutomaticRunning && !startWindow.IsVisible && supply.Handoff == PcbSupplyHandoff.Holding,
                    TimeSpan.FromSeconds(2)),
                    startState.AlarmDetail ?? string.Join(", ", startOperation.StartBlockMessages.Select(message => message.Text)));
                Assert.True(VirtualTestSupport.IsAt(supplyMotion, handoff));
                Assert.True(startIo.GetOutput(OutputIo.PcbSupplyGripperClosed));
                Assert.True(startIo.GetOutput(OutputIo.PcbSupplyIpmFixerForward));
                Assert.True(startOperation.StartCommand.IsRunning);
                Assert.True(startOperation.ConfirmStartCommand.IsRunning);
                await startOperation.StopCommand.ExecuteAsync(null);
                await starting.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(startState.AutomaticRunning);
            }
            finally
            {
                await startOperation.ShutdownAsync();
                await startMachine.ShutdownAsync();
            }
        }
        finally
        {
            operation.StartCommand.Cancel();
            Application.Current.Resources.Remove(typeof(StartConfirmationWindow));
        }

        var normalStyle = new Style(typeof(PcbResultsWindow));
        normalStyle.Setters.Add(new Setter(Window.ShowActivatedProperty, false));
        normalStyle.Setters.Add(new Setter(Window.ShowInTaskbarProperty, false));
        normalStyle.Setters.Add(new Setter(UIElement.OpacityProperty, 0d));
        var failedStyle = new Style(typeof(PcbResultsWindow), normalStyle);
        failedStyle.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(PcbResultsWindow))
        {
            VisualTree = new FrameworkElementFactory(typeof(FailedDetailsLayout)),
        }));
        var resources = Application.Current.Resources;
        var originalStyle = resources[typeof(PcbResultsWindow)];
        var selectionHandler = typeof(OperationView).GetMethod("OnPcbSelectionChanged",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var boltId = Guid.NewGuid();
        var result = new BoltResult(true, 10.09)
        {
            Controller = new BoltControllerData("COM10", 1, 112, 988, 1, 10, 863,
                4617, 23, 4640, 1, 0, 0, 1, 0, null),
        };
        var record = new PcbRecord(1, DateTimeOffset.Now, DateTimeOffset.Now, "Test", HeatSinkSlot.HeatSink1,
            null, AssemblyResult.Pending, AssemblyResult.Pending, AssemblyResult.Pending,
            new Dictionary<Guid, BoltResult>(), new Dictionary<Guid, BoltResult> { [boltId] = result },
            []) { FiducialError = "Fiducial 2: not found", IsFiducialNgExcluded = true };
        var selection = new SelectionChangedEventArgs(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent,
            Array.Empty<PcbRecord>(), new[] { record });
        try
        {
            resources[typeof(PcbResultsWindow)] = failedStyle;
            var exception = Assert.Throws<TargetInvocationException>(() =>
                selectionHandler.Invoke(operationView, [operationView, selection]));
            Assert.Equal("Simulated PCB details layout failure.", exception.GetBaseException().Message);
            Assert.Null(operation.PcbDetails.Record);
            Assert.Empty(Application.Current.Windows.OfType<PcbResultsWindow>());

            resources[typeof(PcbResultsWindow)] = normalStyle;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                selectionHandler.Invoke(operationView, [operationView, selection]);
                var detailsWindow = Assert.Single(Application.Current.Windows.OfType<PcbResultsWindow>());
                Assert.True(detailsWindow.IsVisible);
                Assert.Same(record, operation.PcbDetails.Record);
                detailsWindow.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.Equal(record.FiducialError, ((TextBlock)detailsWindow.FindName("FiducialErrorText")).Text);
                var results = (DataGrid)detailsWindow.FindName("BoltResultsGrid");
                var selected = Assert.Single(operation.PcbDetails.BoltResults);
                Assert.Same(selected, results.SelectedItem);
                Assert.Equal(selected.HeadLabel, Assert.IsType<TextBlock>(results.Columns[1].GetCellContent(selected)).Text);
                var turnsColumn = results.Columns.Single(column => Equals(column.Header, UiText.Get("Turns")));
                Assert.Equal("12.889", Assert.IsType<TextBlock>(turnsColumn.GetCellContent(selected)).Text);
                detailsWindow.Close();
                Assert.Null(operation.PcbDetails.Record);
            }
        }
        finally
        {
            foreach (var detailsWindow in Application.Current.Windows.OfType<PcbResultsWindow>().ToArray())
                detailsWindow.Close();
            if (originalStyle is null)
                resources.Remove(typeof(PcbResultsWindow));
            else
                resources[typeof(PcbResultsWindow)] = originalStyle;
        }

        var diagnostics = services.GetRequiredService<DiagnosticWindowManager>();
        var navigation = services.GetRequiredService<MainViewModel>();
        var machineState = services.GetRequiredService<MachineState>();
        var maintenanceButtons = new[]
        {
            navigation.OpenOutputsCommand, navigation.OpenMotionCommand, navigation.OpenProtocolCommand,
        }.Select(command =>
        {
            var button = new Button { Command = command };
            button.SetBinding(UIElement.IsEnabledProperty,
                new Binding(nameof(MainViewModel.IsMaintenanceAccessAllowed)) { Source = navigation });
            return button;
        }).ToArray();
        foreach (var (windowType, open) in new (Type Type, Action Open)[]
        {
            (typeof(InputWindow), diagnostics.OpenInputs),
            (typeof(OutputWindow), diagnostics.OpenOutputs),
            (typeof(MotionDiagnosticsWindow), diagnostics.OpenMotion),
            (typeof(ProtocolWindow), diagnostics.OpenProtocol),
            (typeof(LogWindow), diagnostics.OpenLogs),
        })
        {
            var hiddenStyle = new Style(windowType);
            hiddenStyle.Setters.Add(new Setter(Window.ShowActivatedProperty, false));
            hiddenStyle.Setters.Add(new Setter(Window.ShowInTaskbarProperty, false));
            hiddenStyle.Setters.Add(new Setter(UIElement.OpacityProperty, 0d));
            var brokenStyle = new Style(windowType, hiddenStyle);
            brokenStyle.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(windowType)
            {
                VisualTree = new FrameworkElementFactory(typeof(FailedDetailsLayout)),
            }));
            var previousStyle = resources[windowType];
            // These windows declare a local Style. Exercise their owner-assignment
            // failure instead of replacing the shutdown style used by the window.
            var invalidOwner = windowType == typeof(MotionDiagnosticsWindow)
                ? new Window() : null;
            try
            {
                diagnostics.Owner = invalidOwner;
                resources[windowType] = brokenStyle;
                var failure = Xunit.Record.Exception(open);
                Assert.True(failure is InvalidOperationException,
                    $"{windowType.Name}: {failure?.ToString() ?? "No exception"}; manual={services.GetRequiredService<MachineState>().ManualMode}");
                if (invalidOwner is null)
                    Assert.Equal("Simulated PCB details layout failure.", failure!.Message);
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => !Application.Current.Windows.Cast<Window>().Any(window => window.GetType() == windowType),
                    TimeSpan.FromSeconds(2)));

                resources[windowType] = hiddenStyle;
                diagnostics.Owner = null;
                await Task.Run(() => machineState.AutomaticRunning = true);
                open();
                var reopened = Application.Current.Windows.Cast<Window>().Single(window => window.GetType() == windowType);
                Assert.True(reopened.IsVisible);
                await Task.Run(() => io.SetInput(InputIo.AutoMode, false));
                Assert.NotNull(reopened);
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => maintenanceButtons.All(button => !button.IsEnabled), TimeSpan.FromSeconds(2)));
                if (windowType == typeof(InputWindow) || windowType == typeof(LogWindow))
                {
                    Assert.True(reopened.IsVisible); // Read-only windows stay available in AUTO.
                    reopened.Close();
                }
                Assert.True(await VirtualTestSupport.WaitUntilAsync(() => !reopened.IsVisible, TimeSpan.FromSeconds(2)));
                if (windowType != typeof(InputWindow) && windowType != typeof(LogWindow))
                {
                    open(); // Direct calls must not bypass the sidebar restriction.
                    Assert.DoesNotContain(Application.Current.Windows.Cast<Window>(), window => window.GetType() == windowType);
                }
            }
            finally
            {
                machineState.AutomaticRunning = false;
                io.SetInput(InputIo.AutoMode, true);
                diagnostics.Owner = null;
                invalidOwner?.Close();
                foreach (var window in Application.Current.Windows.Cast<Window>()
                    .Where(window => window.GetType() == windowType).ToArray())
                    window.Close();
                if (previousStyle is null)
                    resources.Remove(windowType);
                else
                    resources[windowType] = previousStyle;
            }
        }

        foreach (var maintenancePage in new[] { AppPage.ManualHardware, AppPage.Teaching, AppPage.Settings })
        {
            await navigation.NavigateCommand.ExecuteAsync(maintenancePage);
            Assert.Equal(maintenancePage, navigation.SelectedPage);
            await Task.Run(() => io.SetInput(InputIo.AutoMode, false));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => navigation.SelectedPage == AppPage.Operation && !navigation.NavigateCommand.IsRunning,
                TimeSpan.FromSeconds(2)));
            await navigation.NavigateCommand.ExecuteAsync(maintenancePage);
            Assert.Equal(AppPage.Operation, navigation.SelectedPage);
            await navigation.NavigateCommand.ExecuteAsync(AppPage.Inspection);
            Assert.Equal(AppPage.Inspection, navigation.SelectedPage);
            io.SetInput(InputIo.AutoMode, true);
        }
        try
        {
            // MANUAL keeps menus available during a running sequence; device operations stay interlocked.
            await Task.Run(() => machineState.AutomaticRunning = true);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => maintenanceButtons.All(button => button.IsEnabled), TimeSpan.FromSeconds(2)));
            Assert.True(navigation.IsNavigateAllowed(AppPage.Operation));
            Assert.True(navigation.IsNavigateAllowed(AppPage.Inspection));
            Assert.True(navigation.IsNavigateAllowed(AppPage.ManualHardware));
            Assert.True(navigation.IsNavigateAllowed(AppPage.Teaching));
            Assert.True(navigation.IsNavigateAllowed(AppPage.Settings));
            Assert.False(machineState.SetupEnabled);
            Assert.False(machineState.SetupEditingEnabled);
        }
        finally
        {
            machineState.AutomaticRunning = false;
        }
        Assert.True(await VirtualTestSupport.WaitUntilAsync(
            () => maintenanceButtons.All(button => button.IsEnabled), TimeSpan.FromSeconds(2)));
        await navigation.NavigateCommand.ExecuteAsync(AppPage.Operation);

        var conveyorEnabled = new CheckBox();
        conveyorEnabled.SetBinding(
            System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            new Binding("Units.MainConveyor") { Source = operation, Mode = BindingMode.OneWay });
        foreach (var enabled in new[] { false, true })
        {
            operation.Units.MainConveyor = enabled;
            operation.Activate();
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => conveyorEnabled.IsChecked == enabled,
                TimeSpan.FromSeconds(2)));
        }

        var sensor = new CheckBox();
        foreach (var (path, signal) in new[]
        {
            ("Signals.Inputs[MainConveyorEntryCarrierDetected].IsOn", InputIo.MainConveyorEntryCarrierDetected),
            ("Signals.Inputs[PcbSupplyGripperClosed].IsOn", InputIo.PcbSupplyGripperClosed),
            ("Signals.Inputs[PcbPlacementVacuumDetected].IsOn", InputIo.PcbPlacementVacuumDetected),
            ("Signals.Inputs[PickupHeadVacuumDetected].IsOn", InputIo.PickupHeadVacuumDetected),
            ("Placement.Station.CarrierPresent", InputIo.PcbPlacementHeatSink1Present),
            ("Signals.Inputs[NgCarrierDetected].IsOn", InputIo.NgCarrierDetected),
            ("Signals.Inputs[NgShuttleCarrierDetected].IsOn", InputIo.NgShuttleCarrierDetected),
        })
        {
            sensor.SetBinding(
                System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding(path) { Source = operation, Mode = BindingMode.OneWay });
            foreach (var detected in new[] { true, false })
            {
                await Task.Run(() => io.SetInput(signal, detected));
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => sensor.IsChecked == detected,
                    TimeSpan.FromSeconds(2)));
            }
        }

        var running = new CheckBox();
        foreach (var signal in new[] { OutputIo.MainConveyorRun, OutputIo.NgConveyorRun })
        {
            running.SetBinding(
                System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding($"Signals.Outputs[{signal}].IsOn") { Source = operation, Mode = BindingMode.OneWay });
            foreach (var on in new[] { true, false })
            {
                await Task.Run(() => io.SetOutput(signal, on));
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => running.IsChecked == on,
                    TimeSpan.FromSeconds(2)));
            }
        }

        var bus = new VirtualAdcBus();
        bus.Open("Virtual", 19200);
        var adcModel = new AdcProtocolViewModel(bus, new VirtualAdcBus(), services.GetRequiredService<IIoService>(), new HantasSettings(), machine, services.GetRequiredService<MachineState>());
        var mlcpConnection = new MlcpTests.TestConnection();
        using var mlcpController = new MlcpController(mlcpConnection);
        var mlcpModel = new MlcpProtocolViewModel(mlcpController, machineState, services.GetRequiredService<MachineController>(),
            services.GetRequiredService<ILogger<MlcpProtocolViewModel>>());
        var adc = new ProtocolWindow(adcModel, mlcpModel)
        {
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
        };
        var frames = (TextBox)adc.FindName("FrameLogBox");
        var uiThread = Environment.CurrentManagedThreadId;
        var updates = new List<int>();
        adcModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AdcProtocolViewModel.FrameLogText))
                updates.Add(Environment.CurrentManagedThreadId);
        };
        try
        {
            Assert.True(BindingOperations.IsDataBound(frames, TextBox.TextProperty));
            Assert.True(frames.IsReadOnly);
            await Task.Run(() => bus.ReadDeviceInformationAsync(0));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => frames.Text.Contains("RX RAW") && frames.Text.Contains("TX"),
                TimeSpan.FromSeconds(2)));
            Assert.True(frames.Text.IndexOf("RX RAW") < frames.Text.IndexOf("TX"));
            adcModel.IsLogPaused = true;
            frames.SelectAll();
            var selectedFrames = frames.SelectedText;
            Assert.Contains(Environment.NewLine, selectedFrames);
            await Task.Run(() => bus.ReadDeviceInformationAsync(1));
            await adc.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(selectedFrames, frames.SelectedText);
            adcModel.IsLogPaused = false;
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => frames.Text.Length > selectedFrames.Length,
                TimeSpan.FromSeconds(2)));
            Assert.All(updates, thread => Assert.Equal(uiThread, thread));

            var connect = (Button)adc.FindName("ConnectButton");
            connect.Command.Execute(connect.CommandParameter);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => !bus.IsOpen && connect.IsEnabled,
                TimeSpan.FromSeconds(2)));
            Assert.Equal("Disconnected", adcModel.ConnectionStatus);
            connect.Command.Execute(connect.CommandParameter);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => bus.IsOpen && connect.IsEnabled,
                TimeSpan.FromSeconds(2)));
            Assert.Equal("Virtual | 19200", adcModel.ConnectionStatus);

            adc.Show();
            var deviceTabs = (TabControl)adc.FindName("DeviceTabs");
            deviceTabs.SelectedIndex = 1;
            adc.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var mlcpView = (MlcpProtocolView)adc.FindName("MlcpView");
            Assert.Same(mlcpModel, mlcpView.DataContext);
            var measure = (Button)mlcpView.FindName("MeasureButton");
            var recall = (Button)mlcpView.FindName("ReadLastButton");
            var cancel = (Button)mlcpView.FindName("CancelButton");
            var mlcpFrames = (TextBox)mlcpView.FindName("FrameLogBox");
            var measurements = (DataGrid)mlcpView.FindName("MeasurementsGrid");
            Assert.Same(mlcpModel.MeasureCommand, measure.Command);
            Assert.True(measure.IsEnabled);
            var measuring = mlcpModel.MeasureCommand.ExecuteAsync(null);
            Assert.Equal("START\r\n", await mlcpConnection.Commands.Reader.ReadAsync());
            Assert.False(measure.IsEnabled);
            Assert.False(recall.IsEnabled);
            Assert.True(cancel.IsEnabled);
            mlcpConnection.Reply(System.Text.Encoding.ASCII.GetBytes("\x05NG,02,+0.043,OK,-0.025,NG\x03@@\r\n"));
            await measuring;
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            Assert.False(mlcpModel.Result!.Success);
            Assert.Equal(2, measurements.Items.Count);
            Assert.Equal(0.043m, ((MlcpMeasurement)measurements.Items[0]).Value);
            Assert.Equal("NG", ((TextBlock)mlcpView.FindName("ResultHeader")).Text);
            Assert.Contains("START\\r\\n", mlcpFrames.Text);
            Assert.Contains("<ENQ>NG,02", mlcpFrames.Text);
            var verdictCell = Assert.IsType<ContentPresenter>(measurements.Columns[1].GetCellContent(measurements.Items[0]));
            Assert.Equal("OK", Assert.IsType<TextBlock>(VisualTreeHelper.GetChild(verdictCell, 0)).Text);

            // Bad numeric input must not send a command or leave the previous result visible.
            mlcpModel.ResponseTimeoutText = "invalid";
            await mlcpModel.ReadLastCommand.ExecuteAsync(null);
            Assert.NotNull(mlcpModel.ErrorMessage);
            Assert.Null(mlcpModel.Result);
            Assert.False(mlcpConnection.Commands.Reader.TryRead(out _));
            mlcpModel.ResponseTimeoutText = "3";
            var reading = mlcpModel.ReadLastCommand.ExecuteAsync(null);
            Assert.Equal("RECALL\r\n", await mlcpConnection.Commands.Reader.ReadAsync());
            mlcpConnection.Reply(System.Text.Encoding.ASCII.GetBytes("\x05OK,01,+1.25\x03@@\r\n"));
            await reading;
            Assert.True(mlcpModel.Result!.Success);
            Assert.Equal(1.25m, Assert.Single(mlcpModel.Result.Measurements).Value);

            var waiting = mlcpModel.MeasureCommand.ExecuteAsync(null);
            await mlcpConnection.Commands.Reader.ReadAsync();
            adc.Close();
            await waiting;
            Assert.True(await VirtualTestSupport.WaitUntilAsync(() => !adc.IsVisible, TimeSpan.FromSeconds(2)));
            Assert.False(mlcpController.IsOpen);
            Assert.True(mlcpConnection.IsDisposed);
            Assert.Null(mlcpModel.Result);
        }
        finally
        {
            adc.Close();
            bus.Close();
        }

        var teaching = services.GetRequiredService<TeachingViewModel>();
        var main = services.GetRequiredService<MainViewModel>();
        await main.NavigateCommand.ExecuteAsync(AppPage.Teaching);
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        var teachingOutput = teaching.TeachingIoGroups.SelectMany(group => group.Outputs)
            .First(row => row.IsSupported);
        var outputTemplate = (DataTemplate)Application.Current.FindResource("TeachingOutputTemplate");
        var outputPresenter = new ContentPresenter { Content = teachingOutput, ContentTemplate = outputTemplate };
        outputPresenter.ApplyTemplate();
        var outputButton = (Button)outputTemplate.FindName("ToggleOutput", outputPresenter);
        Assert.True(BindingOperations.IsDataBound(outputButton, Button.CommandProperty));
        Assert.Same(teachingOutput.ToggleOutputCommand, outputButton.Command);
        Assert.Null(outputButton.CommandParameter);
        var page = new Border();
        page.SetBinding(
            UIElement.IsEnabledProperty,
            new Binding(nameof(MainViewModel.CurrentPageEnabled)) { Source = main });
        var teachingView = new TeachingView { DataContext = teaching };
        page.Child = teachingView;
        page.Measure(new Size(1600, 900));
        page.Arrange(new Rect(0, 0, 1600, 900));
        page.UpdateLayout();
        teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.Fiducial1);
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        var alignmentButton = (Button)teachingView.FindName("CheckAlignmentButton");
        var registerMark = (Button)teachingView.FindName("RegisterMarkButton");
        var findMark = (Button)teachingView.FindName("FindMarkButton");
        var applyLight = (Button)teachingView.FindName("ApplyLightButton");
        var probeButton = (Button)teachingView.FindName("TeachingProbeButton");
        Assert.Same(teaching.CheckAlignmentCommand, alignmentButton.Command);
        Assert.Same(teaching.InspectionProbe.ToggleOutputCommand, probeButton.Command);
        // Live machine feedback must not invoke WPF command subscribers on the acquisition thread.
        var notifiedOnUi = false;
        void OnAlignmentCommandChanged(object? sender, EventArgs args)
        {
            Assert.True(alignmentButton.Dispatcher.CheckAccess());
            notifiedOnUi = true;
        }
        teaching.CheckAlignmentCommand.CanExecuteChanged += OnAlignmentCommandChanged;
        try
        {
            await Task.Run(() => machineState.AutomaticRunning = true);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.True(notifiedOnUi);
            Assert.False(alignmentButton.IsEnabled);
        }
        finally
        {
            await Task.Run(() => machineState.AutomaticRunning = false);
            await Dispatcher.Yield(DispatcherPriority.Background);
            teaching.CheckAlignmentCommand.CanExecuteChanged -= OnAlignmentCommandChanged;
        }
        var fiducialInput = (TextBox)teachingView.FindName("FiducialThresholdInput");
        fiducialInput.Text = "155";
        fiducialInput.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal(155, teaching.SelectedPoint.Fiducial!.Threshold);
        teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        Assert.Equal("127", fiducialInput.Text);
        teaching.SelectedPcb = HeatSinkSlot.HeatSink1;
        var fiducialCamera = services.GetRequiredService<VirtualCamera>();
        var holeImage = FiducialTests.CircleImage((100, 100, 14));
        for (var index = 0; index < holeImage.Pixels.Length; index++)
            holeImage.Pixels[index] = (byte)(255 - holeImage.Pixels[index]);
        fiducialCamera.SourceImage = holeImage;
        var cameraSettings = services.GetRequiredService<MachineSettings>().InspectionGantry;
        cameraSettings.CameraResolution = 0.1;
        var diameterInput = (TextBox)teachingView.FindName("FiducialDiameterInput");
        diameterInput.Text = "2.8";
        diameterInput.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal(14, teaching.FiducialReferenceRadiusPixels!.Value, 8);
        await services.GetRequiredService<InspectionStation>().HomeHorizontalAsync();
        Assert.False(applyLight.IsEnabled);
        await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
        Assert.True(await VirtualTestSupport.WaitUntilAsync(() => findMark.IsEnabled && registerMark.IsEnabled && applyLight.IsEnabled, TimeSpan.FromSeconds(2)));
        Assert.False(alignmentButton.IsEnabled);
        var lightInput = (TextBox)teachingView.FindName("LiveLightInput");
        var lightText = lightInput.Text;
        lightInput.Text = "300";
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        Assert.False(applyLight.IsEnabled);
        Assert.True(((Button)teachingView.FindName("LiveCameraButton")).IsEnabled);
        lightInput.Text = lightText;
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        Assert.True(applyLight.IsEnabled);
        await teaching.FindFiducialCommand.ExecuteAsync(null);
        Assert.Null(teaching.CameraError);
        Assert.NotNull(teaching.DetectedFiducial);
        Assert.Empty(teaching.SelectedPoint!.Fiducial!.Contour);
        Assert.Null(teaching.SelectedPoint.Fiducial.MarkPosition);
        await teaching.RegisterFiducialCommand.ExecuteAsync(null);
        Assert.Null(teaching.CameraError);
        Assert.NotEmpty(teaching.SelectedPoint!.Fiducial!.Contour);
        Assert.True(teaching.Inspection.IsLiveView);
        Assert.NotNull(teaching.DetectedFiducial);
        Assert.Same(teaching.LiveImage, teaching.CameraImage);
        var registeredName = teaching.Recipes.Current.Name;
        var teachingStore = services.GetRequiredService<MachineStore>();
        Assert.Equal(teaching.SelectedPoint.Fiducial.Contour,
            teachingStore.LoadRecipe(registeredName).BoltInspection.Fiducials1.First.Contour);
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        var teachingCameraView = (InspectionImageView)teachingView.FindName("TeachingCameraView");
        Assert.Null(teachingCameraView.DetectedFiducial);
        var fiducialResultView = (InspectionImageView)teachingView.FindName("FiducialResultView");
        Assert.Same(teaching.FiducialImage, fiducialResultView.Source);
        Assert.Same(teaching.DetectedFiducial, fiducialResultView.DetectedFiducial);
        Assert.Null(teachingCameraView.RegionCommand);
        Assert.Equal(14, teachingCameraView.ReferenceRadiusPixels!.Value, 8);
        Assert.Equal(teaching.SelectedPoint.Fiducial.SearchSizePixels, teachingCameraView.FiducialSearchSize);
        teaching.LiveImage = InspectionPreviewViewModel.CreateBitmap(FiducialTests.CircleImage((110, 95, 14)));
        Assert.Same(teaching.LiveImage, teaching.CameraImage);
        Assert.Same(teaching.FiducialImage, fiducialResultView.Source);
        await teaching.FindFiducialCommand.ExecuteAsync(null);
        Assert.Null(teaching.CameraError);
        Assert.Contains("X ", teaching.FiducialMessage);
        Assert.Contains(UiText.Get("Match score"), teaching.FiducialMessage);
        Assert.True(teaching.Inspection.IsLiveView);
        fiducialCamera.SourceImage = FiducialTests.CircleImage();
        await teaching.FindFiducialCommand.ExecuteAsync(null);
        Assert.NotNull(teaching.CameraError);
        Assert.Null(teaching.DetectedFiducial);
        fiducialCamera.SourceImage = holeImage;
        teaching.RecipeEditor.Name = "";
        Assert.False(registerMark.IsEnabled);
        Assert.True(findMark.IsEnabled);
        await teaching.RegisterFiducialCommand.ExecuteAsync(null);
        Assert.NotNull(teaching.SaveError);
        Assert.Null(teaching.FiducialMessage);
        teaching.RecipeEditor.Name = registeredName;
        Assert.True(registerMark.IsEnabled);
        await teaching.SaveCommand.ExecuteAsync(null);
        Assert.Null(teaching.SaveError);
        Assert.Equal(UiText.Get("Recipe saved"), teaching.FiducialMessage);
        await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(teaching.FiducialImage, teaching.CameraImage);
        Assert.Same(teaching.DetectedFiducial, teachingCameraView.DetectedFiducial);
        fiducialCamera.SourceImage = null;
        var heightBolt = new BoltPoint { X = 1, Y = 2, MinimumHeight = -0.1, MaximumHeight = 0.1 };
        teaching.SelectedPoint = VirtualTestSupport.CreateTeachingPoint(
            new(TeachingTarget.BoltReference, MotionGroup.InspectionGantry, TeachMode.Image) { Bolt = heightBolt },
            services.GetRequiredService<MachineSettings>());
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        var minimumHeight = (TextBox)teachingView.FindName("InspectionMinimumHeightInput");
        var maximumHeight = (TextBox)teachingView.FindName("InspectionMaximumHeightInput");
        minimumHeight.Text = "-0.25";
        minimumHeight.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        maximumHeight.Text = "0.35";
        maximumHeight.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal(-0.25, heightBolt.MinimumHeight);
        Assert.Equal(0.35, heightBolt.MaximumHeight);
        minimumHeight.Text = "invalid";
        minimumHeight.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        Assert.False(((Button)teachingView.FindName("MeasureHeightButton")).IsEnabled);
        teaching.SelectedTeachingUnit = HardwareArea.BoltFastening;
        var feedBolt = new BoltPoint { Head = FasteningHead.Pickup };
        var feedSettings = services.GetRequiredService<MachineSettings>();
        teaching.SelectedPoint = VirtualTestSupport.CreateTeachingPoint(
            new(TeachingTarget.BoltPosition, MotionGroup.BoltFastening, TeachMode.XYOnly) { Bolt = feedBolt }, feedSettings);
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        var feedDistance = (TextBox)teachingView.FindName("PreliminaryFeedDistanceInput");
        var feedSeconds = (TextBox)teachingView.FindName("PreliminaryFeedSecondsInput");
        var preliminaryTorque = (TextBox)teachingView.FindName("PreliminaryMaximumTorqueInput");
        var finalTorque = (TextBox)teachingView.FindName("FasteningMaximumTorqueInput");
        preliminaryTorque.Text = "2.25";
        preliminaryTorque.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        finalTorque.Text = "9";
        finalTorque.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal(2.25, feedBolt.PreliminaryMaximumTorque);
        Assert.Equal(9, feedBolt.MaximumTorque);
        Assert.Equal("0", feedDistance.Text);
        Assert.Equal("1", feedSeconds.Text);
        Assert.True(feedSeconds.IsEnabled);
        feedDistance.Text = "2.25";
        feedDistance.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        feedSeconds.Text = "0.5";
        feedSeconds.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal((2.25, 0.5), (feedBolt.PreliminaryFeedDistance, feedBolt.PreliminaryFeedSeconds));

        feedDistance = (TextBox)teachingView.FindName("FasteningFeedDistanceInput");
        feedSeconds = (TextBox)teachingView.FindName("FasteningFeedSecondsInput");
        Assert.Equal("0", feedDistance.Text);
        Assert.Equal("1", feedSeconds.Text);
        feedDistance.Text = "4.5";
        feedDistance.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        feedSeconds.Text = "0.8";
        feedSeconds.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal((4.5, 0.8), (feedBolt.FeedDistance, feedBolt.FeedSeconds));
        Assert.Equal((2.25, 0.5), (feedBolt.PreliminaryFeedDistance, feedBolt.PreliminaryFeedSeconds));

        var offset = (TextBox)teachingView.FindName("RetighteningZOffsetInput");
        var repeatTime = (TextBox)teachingView.FindName("RetighteningFeedSecondsInput");
        var repeatRow = (Grid)offset.Parent;
        Assert.Equal(Visibility.Visible, repeatRow.Visibility);
        Assert.Empty(offset.Text);
        Assert.Empty(repeatTime.Text);
        offset.Text = "1.25";
        offset.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        repeatTime.Text = "0.5";
        repeatTime.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal(1.25, feedBolt.RetighteningZOffset);
        Assert.Equal(0.5, feedBolt.RetighteningFeedSeconds);
        repeatTime.Text = "";
        repeatTime.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Null(feedBolt.RetighteningFeedSeconds);
        Assert.Equal(0.8, feedBolt.FeedSeconds);

        Assert.True(feedSeconds.IsEnabled);
        Assert.True(feedDistance.IsEnabled);
        Assert.True(((TextBox)teachingView.FindName("PreliminaryFeedSecondsInput")).IsEnabled);
        var nextFeedBolt = new BoltPoint { FeedDistance = 3.75, FeedSeconds = 1.2 };
        teaching.SelectedPoint = VirtualTestSupport.CreateTeachingPoint(
            new(TeachingTarget.BoltPosition, MotionGroup.BoltFastening, TeachMode.XYOnly) { Bolt = nextFeedBolt }, feedSettings);
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        Assert.Equal("3.75", feedDistance.Text);
        Assert.Equal("1.2", feedSeconds.Text);
        Assert.Equal(Visibility.Collapsed, repeatRow.Visibility);
        Assert.Empty(finalTorque.Text);
        finalTorque.Text = "4.5";
        finalTorque.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal(4.5, nextFeedBolt.MaximumTorque);
        finalTorque.Text = "";
        finalTorque.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Null(nextFeedBolt.MaximumTorque);
        Assert.Equal(9, feedBolt.MaximumTorque);
        Assert.True(feedSeconds.IsEnabled);
        teaching.SelectedTeachingUnit = HardwareArea.InspectionGantry;
        var preview = new Image();
        preview.SetBinding(
            Image.SourceProperty,
            new Binding(nameof(TeachingViewModel.LiveImage)) { Source = teaching });
        var light = Assert.IsType<TestLight>(services.GetRequiredService<ILightController>());
        var teachingWindow = new Window
        {
            Content = page, Width = 1600, Height = 900,
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0
        };
        using var releaseStop = new ManualResetEventSlim();
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => preview.Source is System.Windows.Media.Imaging.BitmapSource { IsFrozen: true },
                TimeSpan.FromSeconds(2)));
            light.BeforeOff = () =>
            {
                Assert.NotEqual(uiThread, Environment.CurrentManagedThreadId);
                stopEntered.TrySetResult();
                Assert.True(releaseStop.Wait(TimeSpan.FromSeconds(2)));
            };
            light.FailOff = true;
            var stopping = main.NavigateCommand.ExecuteAsync(AppPage.Settings);
            await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(stopping.IsCompleted);
            Assert.Equal(AppPage.Teaching, main.SelectedPage);
            Assert.False(page.IsEnabled);
            Assert.False(main.RecipeEditingEnabled);
            Assert.False(main.NavigateCommand.CanExecute(AppPage.Settings));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => preview.Source is null,
                TimeSpan.FromSeconds(2)));
            releaseStop.Set();
            await stopping;
            Assert.False(teaching.Inspection.IsLiveView);
            Assert.Equal(AppPage.Teaching, main.SelectedPage);
            Assert.Contains(light.OffFailure.Message, main.NavigationError);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(() => page.IsEnabled, TimeSpan.FromSeconds(2)));
            var failure = await Assert.ThrowsAsync<IOException>(teaching.ShutdownAsync);
            Assert.Same(light.OffFailure, failure);
            Assert.Contains(nameof(TestLight.TurnOff), failure.StackTrace);
            var deactivateFailure = new InvalidOperationException("Teaching deactivation failed.");
            teaching.CarrierImages = new List<RecipeImageItem>();
            void FailDeactivation(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(TeachingViewModel.CarrierImages))
                    throw deactivateFailure;
            }

            teaching.PropertyChanged += FailDeactivation;
            try
            {
                var combined = await Assert.ThrowsAsync<AggregateException>(teaching.ShutdownAsync);
                Assert.Equal(
                    new Exception[] { deactivateFailure, light.OffFailure },
                    combined.Flatten().InnerExceptions);
            }
            finally
            {
                teaching.PropertyChanged -= FailDeactivation;
            }
            light.FailOff = false;
            await main.NavigateCommand.ExecuteAsync(AppPage.Settings);
            Assert.Equal(AppPage.Settings, main.SelectedPage);
            Assert.Null(main.NavigationError);

            var settings = services.GetRequiredService<SettingsViewModel>();
            var lightTest = settings.TestLightCommand.ExecuteAsync(null);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(() => settings.PendingLightOffChannel is not null, TimeSpan.FromSeconds(2)));
            releaseStop.Reset();
            stopEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var returning = main.NavigateCommand.ExecuteAsync(AppPage.Teaching);
            await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(AppPage.Settings, main.SelectedPage);
            Assert.False(page.IsEnabled);
            Assert.False(lightTest.IsCompleted);
            io.SetInput(InputIo.AutoMode, false);
            releaseStop.Set();
            await returning;
            await lightTest;
            Assert.Equal(AppPage.Operation, main.SelectedPage);
            Assert.False(light.IsOn);
            io.SetInput(InputIo.AutoMode, true);
            await main.NavigateCommand.ExecuteAsync(AppPage.Teaching);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            Assert.True(light.IsOn);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);

            var live = new CheckBox();
            live.SetBinding(
                System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding("Inspection.IsLiveView")
                { Source = teaching, Mode = BindingMode.OneWay });
            var state = services.GetRequiredService<MachineState>();
            foreach (var hardwareReset in new[] { false, true })
            {
                await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => live.IsChecked == true && preview.Source is not null,
                    TimeSpan.FromSeconds(2)));
                Assert.True(light.IsOn);
                state.SetError(MachineAlarm.Inspection);
                Assert.True(machine.IsResetAllowed);
                if (hardwareReset)
                    await Task.Run(() => io.SetInput(InputIo.ResetButton, true));
                else
                    await main.Operation.ResetCommand.ExecuteAsync(null);

                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => live.IsChecked == false && preview.Source is null
                        && !state.IsRunning && state.Alarm == MachineAlarm.None,
                    TimeSpan.FromSeconds(2)));
                Assert.False(light.IsOn);
                Assert.Null(teaching.CameraError);
                Assert.Equal(MachineAlarm.None, state.Alarm);
                io.SetInput(InputIo.ResetButton, false);
            }

            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            Assert.True(light.IsOn);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);

            await services.GetRequiredService<InspectionStation>().HomeHorizontalAsync();
            teaching.RecipeEditor.Name = "ThreadingScan";
            services.GetRequiredService<MachineSettings>().InspectionGantry.CameraResolution = VirtualImageFactory.InspectionMillimetersPerPixel;
            VirtualTestSupport.TeachVirtualFiducials(teaching.Recipes.Current.BoltInspection.Fiducials1);
            VirtualTestSupport.TeachVirtualFiducials(teaching.Recipes.Current.BoltInspection.Fiducials2);
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
            var firstBolt = teaching.SelectedPoint!;
            // Device failures are reported at the teaching command boundary.
            light.BeforeOn = () => throw new InvalidOperationException("Scan light ON failed.");
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Equal("Scan light ON failed.", teaching.CameraError);
            Assert.False(state.IsRunning);
            Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);

            teachingWindow.Show();
            var liveButton = (Button)teachingView.FindName("LiveCameraButton");
            Assert.Same(teaching.ToggleLiveViewCommand, liveButton.Command);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(() => liveButton.IsEnabled, TimeSpan.FromSeconds(2)));
            var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseStop.Reset();
            light.BeforeOn = () =>
            {
                Assert.NotEqual(uiThread, Environment.CurrentManagedThreadId);
                scanStarted.TrySetResult();
                Assert.True(releaseStop.Wait(TimeSpan.FromSeconds(2)));
            };
            light.BeforeOff = () => Assert.NotEqual(uiThread, Environment.CurrentManagedThreadId);
            var scan = teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            await scanStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(teaching.ToggleLiveViewCommand.CanExecute(null));
            Assert.False(liveButton.IsEnabled);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(scan.IsCompleted);
            Assert.False(teaching.Inspection.IsLiveView);
            teaching.TeachCurrentPositionCommand.Cancel();
            releaseStop.Set();
            await scan.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(teaching.CameraError);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => liveButton.IsEnabled, TimeSpan.FromSeconds(2)),
                $"Live allowed={teaching.IsToggleLiveViewAllowed}; manual={state.ManualMode}; "
                + $"unit={teaching.SelectedTeachingUnit}; capture={teaching.TeachCurrentPositionCommand.IsRunning}");
            teachingWindow.Hide();

            // A committed record stays with its original point even if selection changes during notification.
            light.BeforeOn = null;
            var next = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.DataMatrix);
            void SelectNextOnSave(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(RecipeEditorViewModel.ActiveName))
                    teaching.SelectedPoint = next;
            }
            teaching.RecipeEditor.PropertyChanged += SelectNextOnSave;
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            teaching.RecipeEditor.PropertyChanged -= SelectNextOnSave;
            Assert.Same(next, teaching.SelectedPoint);
            Assert.Equal(2, teaching.CarrierImages.Count); // Registered fiducial and first bolt.
            Assert.Single(teaching.CarrierImages, image => image.Metadata.ReferencePoint == InspectionReferencePoint.Fiducial1);
            Assert.Null(VirtualTestSupport.RecordedImage(teaching));
            teaching.SelectedPoint = firstBolt;
            var firstImage = VirtualTestSupport.RecordedImage(teaching)!;
            Assert.NotNull(firstImage.Image);
            Assert.True(firstImage.Image.IsFrozen);
            // Re-registering an image keeps the bolt's original inspection XY.
            var firstX = firstBolt.Position.Bolt!.X;
            var gantry = services.GetRequiredService<InspectionStation>();
            await gantry.MoveAxisAsync(MotionAxis.X, 10, 10_000);
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            var liveLightOnCalls = light.OnCalls;
            var liveLightOffCalls = light.OffCalls;
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.CameraError);
            Assert.True(teaching.Inspection.IsLiveView);
            Assert.True(light.IsOn);
            // Capture reapplies the selected light level without stopping Live or turning light off.
            Assert.Equal(liveLightOnCalls + 1, light.OnCalls);
            Assert.Equal(liveLightOffCalls, light.OffCalls);
            Assert.Equal(2, teaching.CarrierImages.Count);
            var recordedImage = VirtualTestSupport.RecordedImage(teaching)!;
            Assert.NotSame(firstImage.Image, recordedImage.Image);
            Assert.Equal(firstImage.Metadata.Number, recordedImage.Metadata.Number);
            Assert.Equal(firstX, firstBolt.Coordinates!.X);
            Assert.Equal(firstImage.Metadata.Region, recordedImage.Metadata.Region);
            Assert.Equal(firstX, firstBolt.Position.Bolt!.X);
            var firstMetadata = recordedImage.Metadata;

            // The other heat sink and Data Matrix each own one independent image.
            teaching.SelectedPcb = HeatSinkSlot.HeatSink2;
            await teaching.AddBoltPointCommand.ExecuteAsync(null);
            var secondBolt = teaching.SelectedPoint!;
            Assert.NotNull(VirtualTestSupport.RecordedImage(teaching));
            Assert.Equal(3, teaching.CarrierImages.Count);
            Assert.NotNull(firstBolt.Position.Bolt!.InspectionPosition);
            Assert.NotNull(secondBolt.Position.Bolt!.InspectionPosition);
            teaching.SelectedPcb = HeatSinkSlot.HeatSink1;
            teaching.SelectedPoint = firstBolt;
            Assert.Same(firstMetadata, VirtualTestSupport.RecordedImage(teaching)!.Metadata);
            foreach (var heatSink in Enum.GetValues<HeatSinkSlot>())
            {
                teaching.SelectedPcb = heatSink;
                teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.DataMatrix);
                Assert.Null(VirtualTestSupport.RecordedImage(teaching));
                await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
                Assert.True(teaching.Inspection.HasBarcodeRegion(heatSink));
            }
            Assert.Equal(5, teaching.CarrierImages.Count);
            Assert.True(teaching.Inspection.IsLiveView);

            var originalName = teaching.RecipeEditor.ActiveName;
            teaching.RecipeEditor.Name = "ThreadingScanCopy";
            await teaching.RecipeEditor.SaveAsync();
            await teaching.RecipeEditor.LoadCommand.ExecuteAsync("ThreadingScanCopy");
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => teaching.CarrierImages.Count == 5, TimeSpan.FromSeconds(2)));
            teaching.SelectedPoint = teaching.FilteredPoints.Single(point => point.Position.Target == TeachingTarget.DataMatrix);
            var unchanged = teaching.CarrierImages.Where(image => image != VirtualTestSupport.RecordedImage(teaching)).ToArray();
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            await teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
            Assert.Null(teaching.CameraError);
            Assert.Null(teaching.RecipeEditor.Error);
            Assert.Equal(5, teaching.CarrierImages.Count);
            Assert.All(unchanged, image => Assert.Contains(image, teaching.CarrierImages));
            await teaching.ToggleLiveViewCommand.ExecuteAsync(null);
            foreach (var closeTeaching in new[] { false, true })
            {
                var captureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                releaseStop.Reset();
                light.BeforeOn = () =>
                {
                    captureStarted.TrySetResult();
                    Assert.True(releaseStop.Wait(TimeSpan.FromSeconds(2)));
                };
                var previous = VirtualTestSupport.RecordedImage(teaching);
                var capture = teaching.TeachCurrentPositionCommand.ExecuteAsync(null);
                await captureStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var closing = closeTeaching ? teaching.ShutdownAsync() : Task.CompletedTask;
                if (!closeTeaching)
                    io.SetInput(InputIo.AutoMode, false);
                releaseStop.Set();
                await Task.WhenAll(capture, closing).WaitAsync(TimeSpan.FromSeconds(2));
                var saved = services.GetRequiredService<MachineStore>().LoadRecipe(teaching.RecipeEditor.ActiveName);
                Assert.Equal(5, saved.CarrierImages.Count);
                Assert.Equivalent(previous!.Metadata, saved.CarrierImages.Single(image => image.Number == previous.Metadata.Number));
                Assert.Null(teaching.CameraError);
                Assert.False(services.GetRequiredService<OperationCancellation>().HasActiveOperations);
                light.BeforeOn = null;
                io.SetInput(InputIo.AutoMode, true);
                teaching.Activate();
                Assert.True(await VirtualTestSupport.WaitUntilAsync(
                    () => teaching.CarrierImages.Count == 5 && teaching.IsTeachCurrentPositionAllowed,
                    TimeSpan.FromSeconds(2)));
            }
            var originalRecipe = services.GetRequiredService<MachineStore>().LoadRecipe(originalName);
            Assert.Equal(5, originalRecipe.CarrierImages.Count);
        }
        finally
        {
            releaseStop.Set();
            light.BeforeOn = null;
            light.BeforeOff = null;
            light.FailOff = false;
            teachingWindow.Close();
            await teaching.ShutdownAsync();
        }
    }

    private static (Button Button, TextBlock Feedback) BindOutputRow(OutputWindow window, OutputSignalRow row)
    {
        var list = ((Grid)window.Content).Children.OfType<ListBox>().Single();
        var presenter = new ContentPresenter { Content = row, ContentTemplate = list.ItemTemplate };
        presenter.ApplyTemplate();
        return (
            (Button)list.ItemTemplate.FindName("ToggleOutput", presenter),
            (TextBlock)list.ItemTemplate.FindName("FeedbackStatus", presenter));
    }

    private static async Task VerifyLogBindingsAsync()
    {
        var log = new ApplicationLog();
        using var loggerFactory = log.CreateLoggerFactory();
        var logger = loggerFactory.CreateLogger<UiBindingTests>();
        logger.LogInformation("Before opening logs");
        var window = new LogWindow(new LogViewModel(log));
        var model = Assert.IsType<LogViewModel>(window.DataContext);
        var text = (TextBox)window.FindName("LogText");
        var uiThread = Environment.CurrentManagedThreadId;
        var updateThreads = new List<int>();
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LogViewModel.Text))
                updateThreads.Add(Environment.CurrentManagedThreadId);
        };
        try
        {
            Assert.True(BindingOperations.IsDataBound(text, TextBox.TextProperty));
            Assert.True(text.IsReadOnly);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => text.Text.Contains("Before opening logs"),
                TimeSpan.FromSeconds(2)));

            await Task.Run(() => logger.LogInformation("Newest background entry"));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => text.Text.Contains("Newest background entry"),
                TimeSpan.FromSeconds(2)));
            Assert.StartsWith(log.Snapshot().Last().Text, text.Text);

            model.IsPaused = true;
            var paused = text.Text;
            text.SelectAll();
            Assert.Equal(paused, text.SelectedText);
            Assert.Contains(Environment.NewLine, text.SelectedText);
            await Task.Run(() => logger.LogInformation("Entry while paused"));
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(paused, text.Text);
            Assert.Equal(paused, text.SelectedText);
            model.IsPaused = false;
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => text.Text.Contains("Entry while paused"),
                TimeSpan.FromSeconds(2)));

            model.ClearCommand.Execute(null);
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => text.Text.Length == 0,
                TimeSpan.FromSeconds(2)));
            await Task.Run(() => logger.LogInformation("Entry after clear"));
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => text.Text.Contains("Entry after clear"),
                TimeSpan.FromSeconds(2)));
            Assert.Equal(log.Snapshot().Last().Text, text.Text);
            Assert.Contains(log.Snapshot(), entry => entry.Message == "Before opening logs");
            Assert.All(updateThreads, thread => Assert.Equal(uiThread, thread));
        }
        finally
        {
            window.Close();
        }

        var notificationsAfterClose = 0;
        model.PropertyChanged += (_, _) => notificationsAfterClose++;
        await Task.Run(() => logger.LogInformation("After closing logs"));
        Assert.Equal(0, notificationsAfterClose);
        var reopened = new LogWindow(new LogViewModel(log));
        try
        {
            var reopenedText = (TextBox)reopened.FindName("LogText");
            Assert.True(await VirtualTestSupport.WaitUntilAsync(
                () => reopenedText.Text.Contains("After closing logs"),
                TimeSpan.FromSeconds(2)));
            Assert.StartsWith(log.Snapshot().Last().Text, reopenedText.Text);
            Assert.Contains("Before opening logs", reopenedText.Text);
        }
        finally
        {
            reopened.Close();
        }
    }

    private static async Task VerifyDirectBindingsAsync(ServiceProvider services, OutputWindow window)
    {
        var io = services.GetRequiredService<VirtualIoService>();
        var machine = services.GetRequiredService<MachineController>();
        var signals = services.GetRequiredService<IoSignals>();
        // These rows have no owning view refreshing commands. The production template
        // must follow their nested IO objects without relayed row notifications.
        var light = new OutputSignalRow(signals.Outputs[OutputIo.MachineLight], machine);
        var button = BindOutputRow(window, light).Button;
        var notifications = 0;
        light.PropertyChanged += (_, _) => notifications++;
        foreach (var on in new[] { true, false })
        {
            await Task.Run(() => io.SetOutput(OutputIo.MachineLight, on));
            Assert.True(
                await VirtualTestSupport.WaitUntilAsync(
                    () => (string?)button.Content == (on ? "OFF" : "ON"),
                    TimeSpan.FromSeconds(2)));
        }

        Assert.Equal(0, notifications);

        var stopper = new OutputSignalRow(signals.Outputs[OutputIo.PcbPlacementStopperUp], machine);
        var feedback = BindOutputRow(window, stopper).Feedback;
        await Task.Run(
            () =>
            {
                io.SetOutput(OutputIo.PcbPlacementStopperUp, true);
                io.SetInput(InputIo.PcbPlacementStopperUp, true);
                io.SetInput(InputIo.PcbPlacementStopperDown, false);
            });
        Assert.True(
            await VirtualTestSupport.WaitUntilAsync(() => feedback.Text == "Matched", TimeSpan.FromSeconds(2)));
        await Task.Run(() => io.SetInput(InputIo.PcbPlacementStopperUp, false));
        Assert.True(
            await VirtualTestSupport.WaitUntilAsync(
                () => feedback.Text == "Not matched",
                TimeSpan.FromSeconds(2)));
        stopper.ToggleCommand.Execute(null);
        Assert.False(io.GetOutput(stopper.Io.Signal));
        Assert.True(stopper.ToggleCommand.CanExecute(null));
        stopper.ToggleCommand.Execute(null);
        Assert.True(io.GetOutput(stopper.Io.Signal));
        Assert.Equal("Not matched", feedback.Text);
        // A second click reads the device even before the first DO snapshot arrives.
        var signal = signals.Outputs[OutputIo.MainConveyorRun];
        var pending = new OutputSignalRow(
            new IoOutputStatus(signal.Signal, signal.Area, signal.Section, io, signals.Inputs),
            machine);
        var pendingButton = BindOutputRow(window, pending).Button;
        pending.ToggleCommand.Execute(null);
        Assert.Null(pending.Io.IsOn);
        Assert.True(io.GetOutput(signal.Signal));
        Assert.True(pendingButton.IsEnabled);
        Assert.Same(pending.ToggleCommand, pendingButton.Command);
        pendingButton.Command.Execute(null);
        Assert.False(io.GetOutput(OutputIo.MainConveyorRun));
    }

    public sealed class FailedDetailsLayout : FrameworkElement
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            throw new InvalidOperationException("Simulated PCB details layout failure.");
        }
    }

    private sealed class TestLight : ILightController
    {
        public TestLight()
        {
            OffFailure = new("Simulated live light OFF failure.");
        }

        public Action? BeforeOn { get; set; }
        public Action? BeforeOff { get; set; }
        public int OnCalls { get; private set; }
        public int OffCalls { get; private set; }
        public bool IsOn { get; private set; }
        public bool FailOff { get; set; }
        public IOException OffFailure { get; }

        public void Initialize() { }

        public void SetLevel(int channel, int level) { }

        public void TurnOn(int channel)
        {
            OnCalls++;
            IsOn = true;
            BeforeOn?.Invoke();
        }

        public void TurnOffAll()
        {
            OffCalls++;
            IsOn = false;
        }

        public void TurnOff(int channel)
        {
            OffCalls++;
            BeforeOff?.Invoke();
            if (FailOff)
                throw OffFailure;
            IsOn = false;
        }
    }
}
