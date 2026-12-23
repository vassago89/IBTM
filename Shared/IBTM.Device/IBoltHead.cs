using System;
using System.Threading;
using System.Threading.Tasks;
using IBTM.Core;

namespace IBTM.Device;

public interface IBoltHead
{
    AdcStatusMonitor? Monitor { get; }

    Task CheckReadyAsync(CancellationToken cancellationToken = default, bool waitForStop = false);
    Task ResetAsync(CancellationToken cancellationToken = default);
    Task SelectPresetAsync(ushort preset, CancellationToken cancellationToken = default, bool resetOnAlarm = true);
    Task<ushort> ReadTorqueCompensationAsync(ushort preset, CancellationToken cancellationToken = default);
    // After fresh RUN ON, approach precedes feed and always stops on early completion.
    // A completion event stops feed when requested; otherwise feed finishes before publishing the result.
    // A positive dry-run duration replaces result waiting with timed motor operation.
    // Deliver a measured result before STOP cleanup so its owner can retain it if cleanup fails.
    // Pass the preset setting captured at operation start; tightening does not query it.
    Task<BoltResult> TightenAsync(
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? feedAsync = null,
        int dryRunMilliseconds = 0,
        Action<BoltResult>? resultReceived = null,
        ushort? torqueCompensationPercent = null,
        bool stopFeedOnCompletion = true,
        Func<CancellationToken, Task>? approachAsync = null,
        BoltFasteningStage stage = BoltFasteningStage.Single);
}
