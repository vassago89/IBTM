# PCB Placement Handler

Empty run standby uses `HandoffPosition.Z`, `HandoffPosition.X` and the heat-sink Y,
outside Supply's handoff area. START raises IPM and handler, reaches standby Z,
moves Y to the first present heat sink (Heat Sink 1 without a target), then X to
handoff X. After placement, keep that heat sink's Y and return Z followed by X.
This Z is also the XY travel height. `HandoffPosition.Y` is used only for receiving
a PCB. `ReceiveZ` is taught separately at the same handoff X/Y.
The former Handler Rotate output operates the IPM support: ON engages (DO31),
OFF retracts (DO30), with separate engaged/retracted feedback.
HOME ALL homes Placement in Y -> Z -> X order to avoid interference, then starts
the other units. Each axis must finish successfully before the next starts.
Individual Placement HOME still homes Z first, followed by X/Y together.

1. Wait outside the handoff until an unfinished carrier is seated with a target heat sink, and Supply reports `Holding`: settled at its give XYZ, Unrotated, and securing the PCB. Placement never receives a PCB ahead of its carrier. Confirm empty IPM support retraction before approaching; a detected PCB with support not retracted blocks a new handoff. Then raise the handler, reach standby Z, prepare the IPM and move to standby X followed by Y. Loss of Supply readiness during this approach stops movement.
2. After the awaited X/Y moves, lower Z to `ReceiveZ` in the same approach operation. Keep the handler cylinder Up, detect the PCB, confirm vacuum holding and engage the IPM support before Supply releases. STOP cancels the operation; a new START does not resume its descent.
3. After Supply fixer and gripper retract, return Z to standby and move only Y to the selected heat sink's placement Y. Keep `PreparingPlacement` until Y settles, then enter `WaitingForSupplyDeparture` and publish `Clear`. Wait for Supply to leave its handoff stage before proceeding.
4. With the carrier seated, retract the IPM support after departure, move to the selected heat sink X, descend to placement Z and lower the handler.
5. Release vacuum, raise IPM and lower IPM to press using the existing IPM Down output. Record the placement, then raise IPM and handler and return Z followed by X to standby, keeping the placement Y. There is no IPM gripper output or open/closed feedback.
6. Wait for Supply readiness before returning to receiving XY for the second PCB, then repeat at Heat Sink 2. Only detected heat sinks are targets; Heat Sink 2 requires no intermediate visit to Heat Sink 1.
7. Complete the carrier only after the final return reaches standby Z and handoff X. Wait there at the last heat sink Y for the next Supply PCB. A cancelled or failed return does not complete the carrier.

`Phase` selects steps within the current run; START selects a fresh initial phase. `AutoUnit.Step` reports only
the current execution/wait and becomes null after STOP. Both are updated through
`EnterStep`; `GetNextStep` and `Handoff` only read state and feedback.
Coordinates do not select stages or heat sinks. `MovingToHandoff` waits for Supply's
`Holding` before approach.
`PrepareHandoffAsync` awaits standby Z, IPM preparation, X, Y and receive Z in sequence,
then PCB detection and vacuum for normal receipt. One feedback monitor and cancellation
scope covers the operation: Supply must stay ready through descent, then until Placement
confirms its own grip. There is no separate descent stage.
`ExecuteStepAsync` returns Z to standby followed by placement Y once Supply is `Released`. Placement publishes `Holding` while securing the PCB at the receiving
position, and `Clear` after the Y departure settles. Internal placement/press stages
are not part of the shared interface. The [handoff contract](../IBTM.PcbSupply/DESIGN.md#direct-handoff-and-live-feedback)
documents these conditions and reference direction.
Handoff readiness uses the completed sequence stage and current axis, lift and grip feedback;
there is no stored handoff coordinate or permanent invalidation after an axis fault.
After Z/Y departure, `WaitingForSupplyDeparture` publishes `Clear` until Supply acknowledges it.
Manual moves do not select a new process stage or start recovery moves.

Teaching lists `PCB Receive Standby` (XYZ, Save) and
`PCB Receive Z` (Z only, saved automatically). Existing settings retain their
standby coordinates. Missing `ReceiveZ` remains untaught and cannot start receipt.

Placement reads `RecipeManager.Current.PcbPlacement` for both state selection and
motion targets; callers do not pass a second recipe into the execution path.

Manual Z Jog/Step can adjust the axis while the handler is lowered. Handler Up is
required before and during X/Y movement, Move To, automatic Z movement and HOME.
The handler cannot be commanded Down while an axis moves. Actual arrival,
seated-carrier and holding/release feedback remain in use. Supply area departure
and relative handler positions do not gate this sequence.

Placement and optional pressing run in `PlacingPcb`. Once the assembly is recorded,
`Retracting` raises IPM and handler and returns Z followed by X before starting
the next PCB or completing the carrier. An empty handler starts with standby preparation.
An already completed carrier keeps its completion and is not placed again.
PCB presence and vacuum are required through arrival at placement Z and checked
again immediately before commanding the handler Down. Both may clear during
lowering and pressing. Handler endpoint feedback, carrier seating and the
selected heat sink remain required. The operation uses its selected carrier and heat-sink target;
it never guesses a heat sink from X/Y. Receipt confirms PCB detection and vacuum
before Supply may release. The IPM press uses `IpmDelaySeconds` for its stroke time
without sensor feedback. After pressing, automatic placement commands it up and
starts handler retraction immediately.
The rotary support still requires engaged/retracted feedback for handoff and lowering.

`MovingToHandoff`, `ReceivingPcb`, `PreparingPlacement`, `PlacingPcb` and
`Retracting` execute their full actuator/motion sequence before the next
state selection. Forward receipt waits
for Supply arrival, release, acknowledgement of departure and a seated carrier. `ExecuteStepAsync` returns
false for those waits; it does not split axis moves or vacuum/IPM actions into
separate state-machine ticks. Placement keeps the original job and cancels its
remaining commands if carrier identity or seating changes.
## Restart with a held PCB

With PCB and vacuum detected, START selects the first present, unfinished heat sink on
the seated S1 carrier. The handler must be up with IPM down output off, known support
feedback and settled axes. No separate resume checkbox is required for this PCB.
At a shared handoff, confirm the two handoff positions (Placement uses Receive Z),
Supply unrotated, both grips and the raised handler. If the IPM support is retracted,
engage it and wait for feedback. Recheck the positions, grips and engaged support
before releasing the Supply fixer and again before opening the gripper.

If Placement is already at the target heat sink Y (within 0.05 mm and outside
the handoff Y tolerance), Supply can be holding the next PCB. Keep that grip and
wait for the current placement to be recorded before starting Supply. Other
positions with both grips active require operator review.

Placement keeps vacuum on and leaves at standby Z followed by the target Y before
Supply starts its pickup sequence. It then runs the normal placement and press at
the selected target. A stop during preparation keeps the original job and leaves
the target unfinished. A PCB on the support without vacuum requires operator review.
With an empty handler the existing confirmation or rework rules apply at S1.
An interrupted IPM press requires operator review. Marking a placement complete
changes only its record. At confirmed restart with vacuum off, retract an active
IPM press before raising the handler and returning Z to standby.
Carrier or support feedback changes during active work stop the run, including waits
between PCBs and the final standby return. Sensor edges never clear its job or completion records.
`HeatSinkAssembly.IsPlacementCompleted` is set only after the full press sequence and final
IPM Down output delay. It is completion history, not a PCB presence sensor. START review lists
each detected heat sink's completion record. Confirmed S1 resume skips recorded placements
on the same seated carrier; a missing record never implies successful placement. A changed
carrier, target configuration or seating feedback revokes UI confirmation. START still checks
held material and all other interlocks. If every placement is recorded, standby return completes
the carrier without receiving another PCB. Clear results resets these placement markers for
rework while preserving assembly identity. A new carrier starts at its first present heat sink.
