using System;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace IBTM.Core;

public enum BoltResultSource
{
    [Description("Controller")]
    Controller,

    [Description("Manual completion")]
    Manual,

    [Description("IO · Assumed OK")]
    IoAssumedOk,

    [Description("Dry run · Not measured")]
    DryRun,

    [Description("IO · Result unavailable")]
    IoResultUnavailable,

    [Description("Fastening interrupted")]
    Interrupted,
}

public sealed record BoltResult(
    bool Success,
    double? Torque,
    BoltResultSource Source = BoltResultSource.Controller,
    string? Error = null)
{
    // PCB history already stores this ID as the result dictionary key.
    [JsonIgnore]
    public Guid BoltId { get; init; }
    public DateTimeOffset? RecordedAt { get; init; }
    public BoltControllerData? Controller { get; init; }
    public BoltFasteningStage Stage { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FasteningHead? ToolHead { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ZFeedDistance { get; init; }
    [JsonIgnore]
    public bool IsFasteningTimeout { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPreliminaryNgExcluded { get; init; }
    public BoltResult? PreliminaryResult { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BoltResult? PreviousFinalResult { get; init; }

    // Samples are stored separately in PcbBoltCurves, keyed by PCB, bolt and stage.
    [JsonIgnore]
    public AdcTorqueCurve? TorqueCurve { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TorqueCurveError { get; init; }

    public BoltResult ForBolt(Guid boltId)
    {
        var preliminary = PreliminaryResult?.ForBolt(boltId);
        var previous = PreviousFinalResult?.ForBolt(boltId);
        if (BoltId == boltId && ReferenceEquals(PreliminaryResult, preliminary) && ReferenceEquals(PreviousFinalResult, previous))
            return this;

        return this with { BoltId = boltId, PreliminaryResult = preliminary, PreviousFinalResult = previous };
    }

    [JsonIgnore]
    public bool IsComplete => Source != BoltResultSource.Interrupted
        && (Stage != BoltFasteningStage.Preliminary || (!Success && !IsPreliminaryNgExcluded));

    [JsonIgnore]
    public bool IsNg => (!Success && IsComplete) || Source == BoltResultSource.DryRun
        || (Source != BoltResultSource.Manual && (PreliminaryResult?.IsNg == true || PreviousFinalResult?.IsNg == true));

    [JsonIgnore]
    public double? CompensatedTorque => Torque * Controller?.TorqueCompensationPercent / 100.0;

    [JsonIgnore]
    public double? MeasuredTurns => Source == BoltResultSource.Controller
        && Controller is { Angle3: >= 0 } data && double.IsFinite(data.Angle3)
        ? data.Angle3 / 360.0 : null;

    [JsonIgnore]
    public double? TotalTurns => Stage switch
    {
        BoltFasteningStage.Final or BoltFasteningStage.FinalBeforeRetightening => MeasuredTurns + PreliminaryResult?.MeasuredTurns,
        BoltFasteningStage.Retightening => MeasuredTurns + PreviousFinalResult?.TotalTurns,
        _ => MeasuredTurns,
    };
}

// The complete ADC result payload. Codes and original registers are retained as received.
public sealed record BoltControllerData(
    string Port,
    byte SlaveAddress,
    ushort EventCount,
    ushort FasteningTimeMilliseconds,
    ushort Preset,
    double TargetTorque,
    ushort TargetSpeedRpm,
    double Angle1,
    double Angle2,
    double Angle3,
    ushort ScrewCount,
    ushort ErrorCode,
    ushort DirectionCode,
    ushort StatusCode,
    ushort SnugAngle,
    ushort[]? Registers)
{
    // Preset setting captured at operation start, separate from the ADC result registers.
    public ushort? TorqueCompensationPercent { get; init; }

    [JsonIgnore]
    public double? CompensatedTargetTorque => TargetTorque * TorqueCompensationPercent / 100.0;
}
