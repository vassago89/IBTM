using System;
using IBTM.Core;

namespace IBTM.Mlcp;

public sealed class MlcpSettings : Setting
{
    public string PortName { get; set; } = "";
    public int BaudRate { get; set; } = 9600;
    public MlcpCommandFormat CommandFormat { get; set; }
    public int ResponseTimeoutMilliseconds
    {
        get;
        set
        {
            if (value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Response timeout must be positive."));
            field = value;
        }
    } = 3000;

    public int FirstMeasurementDelayMilliseconds
    {
        get;
        set
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("First measurement delay must be zero or greater"));
            field = value;
        }
    } = 1_000;

    public int RepeatDelayMilliseconds
    {
        get;
        set
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Repeat delay must be zero or greater"));
            field = value;
        }
    } = 200;
}
