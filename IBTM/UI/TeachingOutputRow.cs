using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using IBTM.Device;

namespace IBTM.UI;

public sealed class TeachingOutputRow
{
    private readonly MachineController _machine;

    public TeachingOutputRow(
        IoOutputStatus io,
        MachineController machine)
    {
        _machine = machine;
        Io = io;
        ToggleOutputCommand = new AsyncRelayCommand(ToggleOutputAsync, () => IsToggleOutputAllowed);
        if (io.Signal == OutputIo.InspectionProbeDown)
            io.PropertyChanged += OnProbeChanged;
    }

    public IoOutputStatus Io { get; }
    public bool IsSupported => MachineController.IsTeachingOutputSupported(Io.Signal);
    internal CancellationToken ViewCancellation { get; set; }

    public bool IsToggleOutputAllowed
    {
        get
        {
            return !ViewCancellation.IsCancellationRequested
                && _machine.IsSetTeachingOutputAllowed(Io);
        }
    }

    internal void Refresh()
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(ToggleOutputCommand.NotifyCanExecuteChanged);
        else
            ToggleOutputCommand.NotifyCanExecuteChanged();
    }

    private void OnProbeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Io.IsOn))
            Refresh();
    }

    public IAsyncRelayCommand ToggleOutputCommand { get; }

    private Task ToggleOutputAsync(CancellationToken cancellationToken)
    {
        return _machine.SetTeachingOutputAsync(Io, cancellationToken, ViewCancellation);
    }
}
