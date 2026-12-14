# Control Surface Dashboard Redesign - Design Note

Status: proposed, 2026-12-06. Covers layout/mapping UX and the widget library for the TiXL-native
control surface (browser dashboard + in-app editor).

## Current implementation (verified)

| Area | Files | Key classes |
|---|---|---|
| Layout model | `Core/Settings/ControlSurfaces/ControlSurfaceLayout.cs` | `ControlSurfaceLayout`, `ControlSurfacePage` (12x8 grid), `ControlSurfaceControl` (grid X/Y/W/H or free `Bounds` 0-1), `ControlSurfaceBinding` (child+input GUIDs, Mode, Curve, Min/Max, Step, OSC feedback address), `ControlSurfaceChannel` (composite slots), `ControlSurfaceSelectorOption` |
| Widget types | `ControlSurfaceControlType` enum | Fader, Knob, Button, Toggle, XYPad, Selector, Label, Meter, Pads, MultiSlider |
| Value mapping | `Core/Settings/ControlSurfaces/ControlSurfaceValueMapper.cs` | clamp -> Linear/EaseIn/EaseOut/SmoothStep -> optional step quantization |
| Validation | `Core/Settings/ControlSurfaces/ControlSurfaceLayoutValidator.cs` | grid/bounds/IDs, per-type binding rules (XY = XBinding+YBinding; Pads/MultiSlider = Channels; Meter must be ReadOnly), channel cap 256 |
| Persistence | `Core/Settings/CompositionSettings.cs` | `ControlSurfaces` list inside project settings (`WriteToJson` ~272, `ReadControlSurfaces` ~457); layout edits call `FlagAsModified()` |
| Dashboard | `EditorControlSurfaces/ControlSurfaceWebServer.cs` | Kestrel, `/`, `/api/layout`, `/api/state`, `/api/values`; state cache keyed `<id>`, `<id>:x`, `<id>:y`, `<id>:c<i>`; DOM built once per page signature with per-widget updaters; OSC feedback via connected UdpClient |
| Value write path | `HandleValueChange` -> `ControlSurfaceValueChange` -> editor `ApplyRemoteChange` | `UndoRedoStack.AddAndExecute(new ChangeInputValueCommand(...))` (undoable); browser-initiated edits are reentrancy-guarded for learn mode |
| Editor UI | `Editor/Gui/Windows/ControlSurfaceWindow.cs` (~2100 lines) | layout/page/control editors, free-placement inputs, per-control binding picker (float params only, `GetSelectedFloatInputs`), channels editor, learn mode (`Map a parameter` via `UndoRedoStack.CommandAdded`), server controls, external OSC/MIDI mapping list |
| Learn | `EditorControlSurfaces/ControlSurfaceLearnMapper.cs` | float -> Fader, bool -> Toggle; null plan = unsupported |

Hard facts that shape the plan:
- The whole value path is float: bindings write `InputValue<float>` only. Learn also accepts bool.
  TiXL has `InputValue<Vector2/3/4>`, `InputValue<bool>`, `InputValue<int>`, `InputValue<string>`,
  `InputValue<Gradient>` in `Core/Model/SymbolPackage.TypeRegistration.cs`.
- Composite value routing already exists: Pads/MultiSlider carry N `Channels`, each an independent
  binding; `/api/values` routes `{controlId, channel, value}` and state keys are per channel.
- Mapping edits (adding/moving/binding controls) currently mutate the layout directly and flag the
  composition modified - there is NO undo/redo for mapping edits (only for values driven through them).
- Missing-parameter handling: bindings store GUIDs; resolution failures are skipped silently today.
- Schema version is 1; the free-placement addition stayed compatible by being additive/optional.

## Plan

### Phase 1 - Widget descriptor foundation (no visual change)
- New Core file `ControlSurfaces/ControlSurfaceWidgetInfo.cs`: a static descriptor table keyed by
  `ControlSurfaceControlType`. Each entry declares: display name, component count (0 = scalar,
  -1 = user-managed channel list, N = fixed slots), slot labels (e.g. `Min/Max`, `X/Y/Z/W`, `R/G/B/A`),
  allowed binding modes, read-only flag, default grid size, tooltip. Validator mode/shape rules and the
  server's `/api/values` routing become descriptor-driven instead of type-switches.
- Fixed-slot widgets reuse the `Channels` mechanism (validator generalizes "composite" to
  "has channels"), so range/vector/color widgets get per-component bindings, state keys, feedback and
  routing for free. XYPad keeps its existing XBinding/YBinding shape.
- Additive `/api/values` support for `{controlId, index, values:[...]}` multi-component writes with the
  legacy single-value payload still accepted.
- Schema version stays 1 (additive fields only). Load-time repair pass adds missing slot channels.
- Tests: descriptor table consistency, validator rules per widget, multi-component round-trips.

### Phase 2 - Widget library, value-family widgets
New types (each = enum value + descriptor entry + dashboard factory + editor defaults):
- `RangeSlider` (2 slots: Min/Max pair)
- `NumberField` (scalar, drag-to-scrub, step-aware)
- `RadioGroup` (segmented selector; same `Options` model as Selector)
- `VectorInput` (2/3/4 slots: X/Y/Z/W -> separate float params; direct `InputValue<VectorN>` targets
  later - see open questions)
- `ColorPicker` (4 slots R/G/B/A, HSV editing client-side, alpha toggle)
- `Timeline` (0..1 scrubber with time-formatted readout; binding target is a time parameter)
- `Graph` (read-only; dashboard-side history buffer over a ReadOnly binding, no protocol change)
- `Header`, `Separator` (layout-only label variants)
Existing coverage: Slider=Fader, Knob, Toggle, Button (momentary/latched), Dropdown=Selector,
XY pad, Step sequencer=Pads (toggle matrix), Meter, Trigger=Button/Trigger mode, Label.
Deferred (need new subsystems, see open questions): `CurveEditor`/Envelope, `ImagePreview`.

### Phase 3 - Mapping UX
- Binding overview panel in `ControlSurfaceWindow`: every binding in one list (page, control, target
  parameter, mode/range), jump-to, edit, remove, reorder. Missing-parameter entries flagged.
- Click-to-bind: "bind selected control to selected parameter" in addition to the existing flows;
  learn mode stays.
- `ControlSurfaceBinding.Invert` (bool) applied in `ControlSurfaceValueMapper` + editor UI.
- Per-control `Unit` string for readout formatting (Hz, dB, %, ms) on dashboard + editor.
- Undo/redo for mapping edits: snapshot command `ChangeControlSurfaceLayoutCommand` (clone-before /
  clone-after swap + FlagAsModified) pushed through `UndoRedoStack`; window re-resolves the layout by
  id after undo/redo and drops stale server state.
- Out-of-range indication: dashboard marks when the live parameter value sits outside the widget's
  [min,max]; editor lists bindings whose target min/max disagree with the widget range.

### Phase 4 - Layout polish
- Dashboard: section grouping (cards following a Header/Separator group visually), consistent
  spacing/typography tokens, mapped/unmapped and read-only badges, per-widget tooltips.
- Editor: resizable free-placement (drag handles on a canvas preview is optional; numeric inputs stay).
- Performance: descriptor lookups cached in dictionaries; no per-frame allocations added to
  `UpdateBrowserFeedback`/`ProcessPendingChanges`; dashboard keeps the build-once/updaters model.

### Integration and safety
- No changes to operators, project files outside `CompositionSettings.ControlSurfaces`, or the DX12
  render path. All new code avoids Windows-only APIs (server/editor code is already platform-neutral).
- Old layouts load unchanged: everything new is additive with defaults; a repair pass normalizes
  loaded widgets (e.g. fills slot channels) instead of rejecting.
- Tests: validator, value mapper (invert/curves/steps), serialization round-trips incl. missing
  operator tolerance, `/api/values` component payloads, learn-mapper extensions; extend the editor
  integration suite with one multi-component HTTP test.

### Commit split (planned)
1. `feat: [control-surface] widget descriptor foundation` (Core table + validator + tests)
2. `feat: [control-surface] multi-component values on the dashboard` (server routing + tests)
3. `feat: [control-surface] range, number, radio, vector, color, timeline, graph widgets` (dashboard + editor)
4. `feat: [control-surface] binding overview and invert/units`
5. `feat: [control-surface] undoable mapping edits`
6. `feat: [control-surface] layout polish (sections, badges, tooltips)`

## Open questions -> decisions (2026-12-06, user-confirmed)
1. Vector bindings: **slots to float parameters only** for Phase 2. VectorInput/ColorPicker map each
   slot (X/Y/Z/W, R/G/B/A) to separate float parameters; direct `InputValue<VectorN>` targets are not
   built in this effort.
2. CurveEditor/Envelope and ImagePreview: **both included** in this effort. ImagePreview will reuse
   the proven texture-readback -> RGBA -> PNG path (`Editor/App/DebugProtocol/WindowCapture.cs`,
   `RenderExport/ScreenshotWriter.cs`, StbImageWriteSharp) against output-setup entities.
3. Step sequencer playback highlight (clock-synced) is out of scope; Pads remains a toggle matrix.
4. Group/tab containers: lightweight visual sections (Header/Separator) first; full nested container
   controls would restructure the JSON and the validator - deferred.
5. OSC/MIDI external mappings are untouched (standing user instruction: no OSC work).
6. Linux/macOS evidence continues via the user-provided Linux runner (pending) + osx-arm64 compile
   checks; no runtime claims without that output.
7. **Native C# first (2026-12-06, user directive): "our dashboard system should be native c#
   where its possible".** All value semantics (mapping, curves, steps, inversion, option snapping,
   validation) already live in C# on the server/editor and must stay there; widget descriptor
   facts (display name, tooltip, read-only, inverted) are computed in C# and served through
   `/api/layout`; the browser page stays a thin rendering+input layer and must not grow business
   logic without a C# counterpart; upcoming editor-side features (CurveEditor, ImagePreview,
   learn-mode undo) are native C#/ImGui first.
