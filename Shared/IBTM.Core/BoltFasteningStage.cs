using System.ComponentModel;

namespace IBTM.Core;

public enum BoltFasteningStage
{
    [Description("Final tightening")]
    Single,

    [Description("Pre-tightening")]
    Preliminary,

    [Description("Final tightening")]
    Final,

    // Stored in historical bolt results and torque curves.
    [Description("Final tightening before retightening")]
    FinalBeforeRetightening,

    [Description("Retightening")]
    Retightening,
}
