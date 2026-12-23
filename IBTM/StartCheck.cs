using System.ComponentModel;

namespace IBTM;

public enum StartArea
{
    [Description("Supply")]
    Supply,
    [Description("Placement")]
    Placement,
    [Description("Pickup")]
    PickupHead,
    [Description("Shooting")]
    ShootingHead,
    [Description("S1 · PCB Placement")]
    Station1,
    [Description("S2 · Bolt Fastening")]
    Station2,
    [Description("S3 · Inspection")]
    Station3,
}

public enum StartCheckState
{
    [Description("Unknown")]
    Unknown,
    [Description("Empty")]
    Empty,
    [Description("Remove material")]
    MaterialRemaining,
    [Description("Unfinished carrier")]
    UnfinishedCarrier,
    [Description("Completed")]
    Completed,
    [Description("Ready to rework")]
    ReworkReady,
    [Description("Ready to resume PCB handoff")]
    HandoffReady,
    [Description("Place held PCB on first unfinished heat sink")]
    PlacementReady,
    [Description("Disabled")]
    Disabled,
    [Description("Ready")]
    Ready,
    [Description("Check NG gripper")]
    NgGripperCheckRequired,
    [Description("Vacuum releases on start")]
    ReleaseOnStart,
    [Description("Reinspect on start")]
    ReinspectOnStart,
}

public enum CarrierWorkAction
{
    [Description("Complete")]
    Complete,
    [Description("Clear results")]
    Clear,
}

public enum BoltWorkAction
{
    CompletePreliminary,
    Complete,
    Rework,
}

public enum StartPreparationAction
{
    [Description("Release material grip")]
    ReleaseMaterial,
    [Description("Raise tooling")]
    RaiseTooling,
    [Description("Raise/lower carrier support")]
    ToggleCarrierSupport,
    [Description("Transfer height")]
    MoveBackupToTransfer,
    [Description("Fastening height")]
    MoveBackupToFastening,
    [Description("Raise/lower stopper")]
    ToggleStopper,

    [Description("Move to rotation position")]
    MoveToRotationPosition,

    [Description("Rotate and release gripper")]
    RotateAndReleaseGripper,

    [Description("Station to standby")]
    MoveToStandby,
}
