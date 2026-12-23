using System.ComponentModel;

namespace IBTM;
// Output admission and automatic conveyor-clearance reasons.
// These do not replace machine alarms or clear their latched state.
public enum OutputBlockReason
{
    [Description("")]
    None = 0,

    [Description("Shutting down")]
    ShuttingDown,
    [Description("Control I/O unavailable")]
    IoUnavailable,
    [Description("Switch to MANUAL")]
    AutoMode,
    [Description("Release both E-stops")]
    EmergencyStop,

    [Description("Raise placement cylinders")]
    PlacementNotRaised,
    [Description("Raise both fastening heads")]
    FasteningNotRaised,
    [Description("Raise NG pickup (UP=ON, DOWN=OFF)")]
    NgPickupNotRaised,
    [Description("NG transfer pending")]
    NgTransferPending,

    [Description("Operation or stop cleanup in progress")]
    Busy,
    [Description("Stop inspection XY before operating the NG pickup, LVDT or S3 backup")]
    InspectionXyNotStopped,
}
