using System;
using System.Text.Json.Serialization;
using IBTM.Core;
using IBTM.Device;

namespace IBTM.BoltFastening;

public sealed class BoltFasteningSettings : Setting
{
    public BoltFasteningSettings()
    {
        Motion = new();
        ShootingHead = new();
        PickupHead = new();
        StopZFeedOnCompletion = true;
        MonitorTorqueCurves = true;
        TorqueCurveSampling = AdcTorqueCurveSampling.Milliseconds30;
        TorqueCurveTimeoutMilliseconds = 1_000;
        TorqueCurveStopTimeoutMilliseconds = 3_000;
    }

    public MotionSettings Motion { get; set; }
    public bool StopZFeedOnCompletion { get; set; }
    // Unset preserves the existing Z motion times.
    public double? FeedAccelerationSeconds
    {
        get;
        set
        {
            if (value is { } seconds && (!double.IsFinite(seconds) || seconds <= 0))
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Use a positive finite acceleration time."));
            field = value;
        }
    }
    public double? FeedDecelerationSeconds
    {
        get;
        set
        {
            if (value is { } seconds && (!double.IsFinite(seconds) || seconds <= 0))
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Use a positive finite deceleration time."));
            field = value;
        }
    }
    public FasteningHead FirstFasteningHead
    {
        get;
        set
        {
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(value));
            field = value;
        }
    }
    [JsonPropertyName("PickupPreliminaryPreset")]
    public ushort PickupFinalPreset
    {
        get;
        set
        {
            if (value is < 1 or > 3)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("IO bolt presets are 1, 2 and 3."));
            field = value;
        }
    } = 1;
    [JsonPropertyName("PickupFinalPreset")]
    public ushort PickupPreliminaryPreset
    {
        get;
        set
        {
            if (value is < 1 or > 3)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("IO bolt presets are 1, 2 and 3."));
            field = value;
        }
    } = 2;

    public ushort PickupRetighteningPreset
    {
        get;
        set
        {
            if (value is < 1 or > 3)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("IO bolt presets are 1, 2 and 3."));
            field = value;
        }
    } = 3;

    public ushort ShootingPcbPreset
    {
        get;
        set
        {
            if (value is < 1 or > 3)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("IO bolt presets are 1, 2 and 3."));
            field = value;
        }
    } = 1;

    public int IpmRetighteningCount
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }
    public bool PickupPreliminaryStartAfterHeadDown { get; set; }
    public bool PickupPreliminaryKeepHeadUp { get; set; }
    public bool PickupFinalResultOnly { get; set; }
    public bool AcceptTorqueError335AtOrAboveTarget { get; set; }

    [JsonPropertyName("ShootingIpmStartDelayMilliseconds")]
    public int PickupPreliminaryStartDelayMilliseconds
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }
    public int PickupFinalStartDelayMilliseconds
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }
    public int ShootingPcbStartDelayMilliseconds
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    public bool MonitorTorqueCurves { get; set; }
    public AdcTorqueCurveSampling TorqueCurveSampling
    {
        get;
        set
        {
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(value));
            field = value;
        }
    }
    public int TorqueCurveTimeoutMilliseconds
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            field = value;
        }
    }
    public int TorqueCurveStopTimeoutMilliseconds
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            field = value;
        }
    }

    public int PickupVacuumDelayMilliseconds
    {
        get;
        set
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Pickup vacuum delay must be zero or greater."));
            field = value;
        }
    } = 100;
    public int PickupRetryCount
    {
        get;
        set
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Pickup retry count must be zero or greater."));
            field = value;
        }
    } = 3;
    public int DryRunMilliseconds
    {
        get;
        set
        {
            if (value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Dry-run duration must be greater than zero."));
            field = value;
        }
    } = 2_000;
    public int ShootingDetectionTimeoutMilliseconds { get; set; } = 3_000;
    public double ShootingArrivalDelaySeconds
    {
        get;
        set
        {
            if (!double.IsFinite(value) || value < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), UiText.Get("Shooting arrival delay must be a finite number of 0 seconds or more."));
            }
            field = value;
        }
    } = 3.0;
    public double SafeZ { get; set; }
    public double? PickupPreliminaryZ
    {
        get;
        set
        {
            if (value is { } z && !double.IsFinite(z))
                throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Use a finite Z position in millimetres."));
            field = value;
        }
    }
    [JsonPropertyName("PickupHeadFeederPosition")]
    public AxisPosition? PickupPosition { get; set; }
    public BoltHeadSettings ShootingHead { get; set; }
    public BoltHeadSettings PickupHead { get; set; }

    public AxisPosition GetBoltPosition(BoltPoint bolt, bool preliminary = false)
    {
        if (!bolt.IsFasteningPositionDefined)
            throw new InvalidOperationException(UiText.Format($"Record fastening XY for {bolt.HeatSink}, bolt {bolt.Id} before moving."));
        var z = bolt.Head switch
        {
            FasteningHead.Shooting => ShootingHead.FasteningZ,
            FasteningHead.Pickup when preliminary => PickupPreliminaryZ
                ?? throw new InvalidOperationException(UiText.Get("Teach pickup IPM preliminary Z before moving.")),
            FasteningHead.Pickup => PickupHead.FasteningZ,
            _ => throw new ArgumentOutOfRangeException(nameof(bolt.Head)),
        };
        return new()
        {
            X = bolt.FasteningX!.Value,
            Y = bolt.FasteningY!.Value,
            Z = z,
        };
    }
}

public sealed class BoltHeadSettings
{
    public double FasteningZ { get; set; }
}
