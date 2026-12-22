using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using IBTM.Core;

namespace IBTM.UI;

public partial class StartConfirmationWindow : Window
{
    private static readonly DependencyProperty s_automaticRunningProperty;
    private readonly OperationViewModel _viewModel;

    static StartConfirmationWindow()
    {
        s_automaticRunningProperty = DependencyProperty.Register(
            nameof(MachineState.AutomaticRunning), typeof(bool), typeof(StartConfirmationWindow),
            new PropertyMetadata(false, OnAutomaticRunningChanged));
    }

    public StartConfirmationWindow(OperationViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        StartAreaSelector.ItemsSource = Enum.GetValues<StartArea>().Where(area => area != StartArea.PickupHead);
        DataContext = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        // Binding delivers the production state change on this window's dispatcher.
        SetBinding(s_automaticRunningProperty,
            new Binding($"{nameof(OperationViewModel.State)}.{nameof(MachineState.AutomaticRunning)}"));
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        CancelButton.Focus();
        await _viewModel.CheckStartCommand.ExecuteAsync(null);
        var messages = _viewModel.StartBlockMessages;
        var first = messages.FirstOrDefault(message => message.Area == StartArea.Station3)
            ?? messages.FirstOrDefault(message => message.Area.HasValue);
        if (first?.Area is { } area)
            ShowStartArea(area);
        FasteningHeatSinkSelector.SelectedValue = _viewModel.SelectedFasteningResumeBolt?.HeatSink ?? HeatSinkSlot.HeatSink1;
    }

    private void OnStartBlockClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkContentElement { DataContext: StartBlockNotice { Area: { } area } notice })
            return;
        ShowStartArea(area);
        if (notice.BoltId is { } id && _viewModel.FasteningResumeBolts.FirstOrDefault(
            bolt => bolt.BoltId == id && bolt.Result?.Source == BoltResultSource.Interrupted) is { } row)
            ShowInterruptedBolt(row);
    }

    private void ShowStartArea(StartArea area)
    {
        _viewModel.SelectStartAreaCommand.Execute(area == StartArea.PickupHead ? StartArea.Station2 : area);
        ControlTabs.SelectedIndex = area == StartArea.PickupHead ? 1 : 0;
        ReviewTabs.SelectedIndex = 0;
    }

    private void OnStartAreaChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StartAreaSelector.SelectedItem is StartArea area && area != _viewModel.SelectedStartArea)
            _viewModel.SelectStartAreaCommand.Execute(area);
    }

    private void OnFasteningRowsFilter(object sender, FilterEventArgs e)
    {
        var heatSink = FasteningHeatSinkSelector?.SelectedValue is HeatSinkSlot selected ? selected : HeatSinkSlot.HeatSink1;
        e.Accepted = e.Item is FasteningResumeRow row && row.HeatSink == heatSink;
    }

    private void OnIndividualReviewVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TabItem { IsVisible: false, IsSelected: true })
            ReviewTabs.SelectedIndex = 0;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OperationViewModel.SelectedStartArea))
            ReviewTabs.SelectedIndex = 0;
        else if (e.PropertyName == nameof(OperationViewModel.SelectedFasteningResumeBolt)
            && _viewModel.SelectedFasteningResumeBolt is { } row)
        {
            FasteningHeatSinkSelector.SelectedValue = row.HeatSink;
            FasteningBoltList.ScrollIntoView(row);
        }
    }

    private void OnInterruptedBoltClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FasteningResumeRow row })
            ShowInterruptedBolt(row);
    }

    private void ShowInterruptedBolt(FasteningResumeRow row)
    {
        ReviewTabs.SelectedIndex = 1;
        FasteningHeatSinkSelector.SelectedValue = row.HeatSink;
        _viewModel.SelectedFasteningResumeBolt = row;
    }

    private void OnFasteningHeatSinkChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
            return;
        var view = ((CollectionViewSource)Resources["FasteningRows"]).View;
        var selected = _viewModel.SelectedFasteningResumeBolt;
        view.Refresh();
        _viewModel.SelectedFasteningResumeBolt = selected is not null && view.Contains(selected)
            ? selected
            : view.Cast<FasteningResumeRow>().FirstOrDefault(row => row.Result?.Source == BoltResultSource.Interrupted)
                ?? view.Cast<FasteningResumeRow>().FirstOrDefault();
    }

    private static void OnAutomaticRunningChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var window = (StartConfirmationWindow)sender;
        if ((bool)e.NewValue && window.IsVisible)
            window.DialogResult = true;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        DataContext = null;
        _viewModel.IsFasteningResumeConfirmed = false;
        _viewModel.IsPlacementResumeConfirmed = false;
        _viewModel.CheckStartCommand.Cancel();
        _viewModel.ChangeCarrierWorkCommand.Cancel();
        _viewModel.CompletePlacementCommand.Cancel();
        _viewModel.ChangeBoltWorkCommand.Cancel();
        _viewModel.PrepareStartAreaCommand.Cancel();
        _viewModel.MoveAllToStandbyCommand.Cancel();
        foreach (var row in _viewModel.StartOutputGroups.Values.SelectMany(rows => rows).Distinct())
            row.ToggleOutputCommand.Cancel();
        if (DialogResult != true)
            _viewModel.ConfirmStartCommand.Cancel();
    }
}
