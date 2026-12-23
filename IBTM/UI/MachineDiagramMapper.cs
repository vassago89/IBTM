using System;
using System.Windows;
using System.Windows.Media;
using IBTM.BoltFastening;
using IBTM.Core;
using IBTM.Device;
using IBTM.Inspection;
using IBTM.PcbPlacement;
using IBTM.PcbSupply;
using IBTM.Storage;

namespace IBTM.UI;

public readonly record struct InspectionToolPositions(Point? Gripper, Point? Camera, Point? Probe);

public sealed class MachineDiagramMapper
{
    private const double ShuttleCenterY = MachineDiagramLayout.NgConveyorTop + MachineDiagramLayout.PlatePadding
        + MachineDiagramLayout.NgPositionHeight / 2;
    private readonly RecipeManager _recipes;
    private readonly PcbSupplySettings _supply;
    private readonly PcbPlacementHandlerSettings _placement;
    private readonly BoltFasteningSettings _fastening;
    private readonly InspectionGantrySettings _gantry;
    private readonly NgCarrierTransferSettings _transfer;
    private static readonly Point s_supplyPcb1;
    private static readonly Point s_supplyPcb2;
    private static readonly Point s_supplyHandoff;
    private static readonly Point s_placementHandoff;
    private static readonly Point s_placementHeatSink1;
    private static readonly Point s_placementHeatSink2;

    static MachineDiagramMapper()
    {
        s_supplyPcb1 = MachineDiagramLayout.Offset(
            MachineDiagramLayout.SupplyPcb1Center,
            MachineDiagramLayout.SupplyToolCenter);
        s_supplyPcb2 = MachineDiagramLayout.Offset(
            MachineDiagramLayout.SupplyPcb2Center,
            MachineDiagramLayout.SupplyToolCenter);
        s_supplyHandoff = MachineDiagramLayout.Offset(
            MachineDiagramLayout.HandoffCenter,
            MachineDiagramLayout.SupplyToolCenter);
        s_placementHandoff = MachineDiagramLayout.Offset(
            MachineDiagramLayout.HandoffCenter,
            MachineDiagramLayout.PlacementToolCenter);
        s_placementHeatSink1 = MachineDiagramLayout.Offset(
            MachineDiagramLayout.PlacementHeatSink1,
            MachineDiagramLayout.PlacementToolCenter);
        s_placementHeatSink2 = MachineDiagramLayout.Offset(
            MachineDiagramLayout.PlacementHeatSink2,
            MachineDiagramLayout.PlacementToolCenter);
    }

    public MachineDiagramMapper(
        RecipeManager recipes,
        PcbSupplySettings supply,
        PcbPlacementHandlerSettings placement,
        BoltFasteningSettings fastening,
        InspectionGantrySettings gantry,
        NgCarrierTransferSettings transfer)
    {
        _recipes = recipes;
        _supply = supply;
        _placement = placement;
        _fastening = fastening;
        _gantry = gantry;
        _transfer = transfer;
    }

    public bool IsSupplyDefined
    {
        get
        {
            if (_recipes.Current.PcbSupply.Pcb1PickPosition.Y is not { } pcb1Y
                || _recipes.Current.PcbSupply.Pcb2PickPosition.Y is not { } pcb2Y)
                return false;
            return MachineDiagramLayout.GetSide(
                new Point(_supply.HandoffPosition.X, _supply.HandoffPosition.Y),
                new Point(
                    _recipes.Current.PcbSupply.Pcb1PickPosition.X,
                    pcb1Y),
                new Point(
                    _recipes.Current.PcbSupply.Pcb2PickPosition.X,
                    pcb2Y)) != 0;
        }
    }

    public bool IsPlacementDefined
    {
        get
        {
            return MachineDiagramLayout.GetSide(
                new Point(
                    _placement.HandoffPosition.X,
                    _placement.HandoffPosition.Y),
                new Point(
                    _recipes.Current.PcbPlacement.HeatSink1PcbPlacementPosition.X,
                    _recipes.Current.PcbPlacement.HeatSink1PcbPlacementPosition.Y),
                new Point(
                    _recipes.Current.PcbPlacement.HeatSink2PcbPlacementPosition.X,
                    _recipes.Current.PcbPlacement.HeatSink2PcbPlacementPosition.Y)) != 0;
        }
    }

    public Point? GetSupplyPosition(MotionPosition current)
    {
        if (current is not { X: { } x, Y: { } y }
            || _recipes.Current.PcbSupply.Pcb1PickPosition.Y is not { } pcb1Y
            || _recipes.Current.PcbSupply.Pcb2PickPosition.Y is not { } pcb2Y)
            return null;
        return FromThreePoints(
            x,
            y,
            new Point(
                _recipes.Current.PcbSupply.Pcb1PickPosition.X,
                pcb1Y),
            new Point(
                _recipes.Current.PcbSupply.Pcb2PickPosition.X,
                pcb2Y),
            new Point(
                _supply.HandoffPosition.X,
                _supply.HandoffPosition.Y),
            s_supplyPcb1,
            s_supplyPcb2,
            s_supplyHandoff);
    }

    public Point? GetPlacementPosition(MotionPosition current)
    {
        if (current is not { X: { } x, Y: { } y })
            return null;
        return FromThreePoints(
            x,
            y,
            new Point(
                _placement.HandoffPosition.X,
                _placement.HandoffPosition.Y),
            new Point(
                _recipes.Current.PcbPlacement.HeatSink1PcbPlacementPosition.X,
                _recipes.Current.PcbPlacement.HeatSink1PcbPlacementPosition.Y),
            new Point(
                _recipes.Current.PcbPlacement.HeatSink2PcbPlacementPosition.X,
                _recipes.Current.PcbPlacement.HeatSink2PcbPlacementPosition.Y),
            s_placementHandoff,
            s_placementHeatSink1,
            s_placementHeatSink2);
    }

    // Rebuild only when the recipe or view changes. Live updates just project the measured XY.
    public (Matrix? Pickup, Matrix? Shooting, Matrix? Camera, Matrix? Gripper) GetToolMaps()
    {
        var recipe = _recipes.Current;
        var camera = new[] { Rect.Empty, Rect.Empty };
        foreach (var bolt in recipe.Pcb.BoltPoints)
            if (bolt.InspectionPosition is { } position)
                camera[(int)bolt.HeatSink].Union(new Point(position.X, position.Y));
        foreach (var slot in Enum.GetValues<HeatSinkSlot>())
        {
            var marks = recipe.BoltInspection.GetFiducials(slot);
            var plane = recipe.BoltInspection.GetHeightReference(slot);
            foreach (var point in new[] { marks.First.MarkPosition, marks.Second.MarkPosition, plane.Point1, plane.Point2, plane.Point3 })
                if (point is not null)
                    camera[(int)slot].Union(new Point(point.X, point.Y));
        }
        foreach (var image in recipe.CarrierImages)
            if (image.IsBarcode && image.Center is { } center)
                camera[(int)image.HeatSink].Union(new Point(center.X, center.Y));

        var inspection = CarrierFrame(camera);
        var pickup = HeadFrame(FasteningHead.Pickup);
        var shooting = HeadFrame(FasteningHead.Shooting);
        var s2 = new Point(MachineDiagramLayout.FasteningHeaderOffset + MachineDiagramLayout.PlateWidth / 2,
            MachineDiagramLayout.CarrierCenterY);
        var s3 = MachineDiagramLayout.InspectionCarrierCenter;

        // Tools on the same gantry travel together.
        var fastening = shooting ?? pickup;
        var headTravel = new Matrix(fastening?.ScaleX ?? 1, 0, 0, fastening?.ScaleY ?? -1, 0, 0);
        if (pickup is { } ipm && _fastening.PickupPosition is { } feeder && feeder.Y > ipm.Center.Y)
        {
            var sensor = new Point(MachineDiagramLayout.HeaderInset + MachineDiagramLayout.PickupFeederWidth / 2,
                MachineDiagramLayout.PickupFeederTop + MachineDiagramLayout.PickupFeederHeight / 2);
            headTravel = TravelTo(ipm.Center, feeder, sensor - s2, headTravel.M11);
        }

        var inspectionTravel = new Matrix(inspection?.ScaleX ?? 1, 0, 0, inspection?.ScaleY ?? -1, 0, 0);
        Point? gripper = null;
        var shuttle = _transfer.ShuttlePlacePosition;
        if (_transfer.CarrierPickupPosition is { } carrier)
        {
            gripper = new Point(carrier.X, carrier.Y);
            if (shuttle.Y != carrier.Y)
                inspectionTravel = TravelTo(gripper.Value, shuttle, new Vector(0, ShuttleCenterY - s3.Y), inspectionTravel.M11);
        }
        return (AtCarrier(headTravel, pickup?.Center, s2), AtCarrier(headTravel, shooting?.Center, s2),
            AtCarrier(inspectionTravel, inspection?.Center, s3), AtCarrier(inspectionTravel, gripper, s3));

        (Point Center, double ScaleX, double ScaleY)? HeadFrame(FasteningHead head)
        {
            var slots = new[] { Rect.Empty, Rect.Empty };
            var offset = new Vector();
            var count = 0;
            foreach (var bolt in recipe.Pcb.BoltPoints)
            {
                if (bolt.Head != head || !bolt.IsFasteningPositionDefined)
                    continue;
                var xy = new Point(bolt.FasteningX!.Value, bolt.FasteningY!.Value);
                slots[(int)bolt.HeatSink].Union(xy);
                if (bolt.InspectionPosition is not { } reference)
                    continue;
                offset += xy - new Point(reference.X, reference.Y);
                count++;
            }
            // Shared bolt IDs align the drawing only. Fastening-only recipes use their own points.
            return count > 0 && inspection is { } frame
                ? (frame.Center + offset / count, frame.ScaleX, frame.ScaleY)
                : CarrierFrame(slots);
        }
    }

    public InspectionToolPositions GetInspectionPositions(
        MotionPosition current, Matrix? cameraMap, Matrix? gripperMap, bool? carrierDetected)
    {
        if (current is not { X: { } x, Y: { } y } || !double.IsFinite(x) || !double.IsFinite(y))
            return default;

        var xy = new Point(x, y);
        var gripper = gripperMap?.Transform(xy);
        if (cameraMap is not { } map)
            return new(gripper, null, null);

        var camera = map.Transform(xy);
        if (gripper is { } pick)
        {
            // Both tools share one X. Use the carrier path during transfer and blend
            // into the taught inspection frame as the empty gripper clears each plate.
            var distance = Math.Min(Math.Abs(pick.Y - MachineDiagramLayout.InspectionCarrierCenter.Y),
                Math.Abs(pick.Y - ShuttleCenterY));
            var weight = carrierDetected == true ? 0 : Math.Min(distance / MachineDiagramLayout.CarrierHeight, 1);
            camera.X = pick.X + (camera.X - pick.X) * weight;
            gripper = new Point(camera.X, pick.Y);
        }

        // Measuring the same point commands camera XY + offset. Draw the tip in the opposite direction.
        var probe = camera - map.Transform(new Vector(_gantry.ProbeOffsetX, _gantry.ProbeOffsetY));

        // Compress only the empty space below S3 to leave the backup side view visible.
        var plateBottom = MachineDiagramLayout.InspectionCarrierCenter.Y + MachineDiagramLayout.PlateHeight / 2;
        var shift = Math.Max(0, Math.Min(camera.Y, probe.Y) - plateBottom) * 0.6;
        camera.Y -= shift;
        probe.Y -= shift;
        return new(gripper, camera, probe);
    }

    private static (Point Center, double ScaleX, double ScaleY)? CarrierFrame(Rect[] slots)
    {
        if (slots[0].IsEmpty && slots[1].IsEmpty)
            return null;

        var first = slots[0].IsEmpty ? slots[1] : slots[0];
        var second = slots[1].IsEmpty ? first : slots[1];
        var x1 = first.Left + first.Width / 2;
        var x2 = second.Left + second.Width / 2;
        var pitch = MachineDiagramLayout.PocketPitch;
        var scaleX = x1 != x2 ? pitch / (x2 - x1)
            : (pitch - MachineDiagramLayout.HeatSinkGap) / Math.Max(first.Width, pitch);
        var x = (x1 + x2) / 2;
        if (slots[0].IsEmpty || slots[1].IsEmpty)
            x += (slots[0].IsEmpty ? -pitch : pitch) / (2 * scaleX);
        var top = Math.Min(first.Top, second.Top);
        var bottom = Math.Max(first.Bottom, second.Bottom);
        var scaleY = -Math.Min(Math.Abs(scaleX),
            (MachineDiagramLayout.CarrierHeight - 2 * MachineDiagramLayout.CarrierContentInset) / Math.Max(bottom - top, 1));
        return (new Point(x, (top + bottom) / 2), scaleX, scaleY);
    }

    private static Matrix TravelTo(Point start, AxisPosition end, Vector route, double scaleX)
    {
        // Preserve lateral motion relative to the taught feeder or transfer path.
        var dy = end.Y - start.Y;
        var drift = (route.X - (end.X - start.X) * scaleX) / dy;
        return new Matrix(scaleX, 0, drift, route.Y / dy, 0, 0);
    }

    private static Matrix? AtCarrier(Matrix travel, Point? origin, Point target)
    {
        if (origin is not { } center)
            return null;
        var offset = target - travel.Transform(center);
        travel.Translate(offset.X, offset.Y);
        return travel;
    }

    private static Point FromThreePoints(
        double x,
        double y,
        Point source1,
        Point source2,
        Point source3,
        Point target1,
        Point target2,
        Point target3)
    {
        var area = MachineDiagramLayout.GetSide(source1, source2, source3);
        if (area == 0)
            return default;

        var first = MachineDiagramLayout.GetSide(new Point(x, y), source2, source3) / area;
        var second = MachineDiagramLayout.GetSide(new Point(x, y), source3, source1) / area;
        var third = 1 - first - second;
        return new Point(
            (first * target1.X) + (second * target2.X) + (third * target3.X),
            (first * target1.Y) + (second * target2.Y) + (third * target3.Y));
    }
}
