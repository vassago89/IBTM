using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace IBTM.UI;

public partial class MachineDiagramView : UserControl
{
    public static readonly DependencyProperty StartChecksProperty;
    public static readonly DependencyProperty SelectedReviewBoltProperty;

    static MachineDiagramView()
    {
        StartChecksProperty = DependencyProperty.Register(
            nameof(StartChecks), typeof(IReadOnlyDictionary<StartArea, StartCheckState>), typeof(MachineDiagramView));
        SelectedReviewBoltProperty = DependencyProperty.Register(
            nameof(SelectedReviewBolt), typeof(FasteningResumeRow), typeof(MachineDiagramView));
    }

    public MachineDiagramView()
    {
        InitializeComponent();
    }

    public IReadOnlyDictionary<StartArea, StartCheckState>? StartChecks
    {
        get => (IReadOnlyDictionary<StartArea, StartCheckState>?)GetValue(StartChecksProperty);
        set => SetValue(StartChecksProperty, value);
    }

    public FasteningResumeRow? SelectedReviewBolt
    {
        get => (FasteningResumeRow?)GetValue(SelectedReviewBoltProperty);
        set => SetValue(SelectedReviewBoltProperty, value);
    }
}
