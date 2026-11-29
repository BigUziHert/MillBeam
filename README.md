# MillBeam 1.5.0

A native Windows desktop CNC and laser controller for GRBL 1.1. Includes serial communication, a built-in simulator, machine setup, jogging, datum management, homing, and a G-code workspace with file streaming and an interactive 3D toolpath preview.

MillBeam uses the approved rounded teal-and-coral logo in the header and a matching Windows icon in the executable, title bar, taskbar, and Alt+Tab. The window title is **MillBeam · G-code Workspace**, and the logo tooltip reads **MillBeam · CNC & Laser Control**. The interface keeps the two mode buttons, large machine/work coordinate readouts, arrow jog controls with a **Keyboard jog** toggle, Set Work, Clear Work, and Probe Z side by side, command console, and Work return button. **Pause** sits to the left of **Stop** and changes to **Resume** while a jog is paused. The single connection badge sits at the far right; the current mode appears beside it only while connected. Hover over the mode indicator to inspect actual settings.

The workspace keeps machine controls on the left, the 3D viewer in the center, and the current job on the right. Below the viewer, a fixed-size strip shows live feed, spindle or laser power, overrides, and input pins. File details and the command console expand when needed. Maximizing the window fits the interface into the available desktop; smaller windows scale the controls to keep the software-stop bar visible. Only console history scrolls. Controller messages stay in the existing indicators and console; job progress and errors appear in the job panel.

Version 1.4.2 gives the **Position & Jog** heading enough vertical space for the full letter shapes, including the bottom of the “g.” The font size is unchanged and the status badge retains its size.

## Run

Open `MillBeam.exe` from the portable Windows x64 release. No installer, administrator privileges, or separate .NET installation is needed for the self-contained release. The logo and icon are embedded in the executable. Source and build scripts are provided separately. To pin it to the taskbar, open MillBeam, right-click its taskbar icon, and choose **Pin to taskbar**.

Version 1.4.4 fixes the error on closing the window. Closing waits for connection cleanup before exiting, including after Disconnect; repeated close requests do not start cleanup again.

1. Close the machine connection in LightBurn or any other controller application.
2. Select the machine's COM port, then **Connect**. Serial settings are 115200 baud, 8 data bits, no parity, one stop bit, and no flow control. The last port that connected successfully is preselected at startup when it is still listed; MillBeam never connects by itself.
3. Wait for the controller's settings and status to appear. The app does not change the mode merely by connecting.
4. Select **Milling Mode** or **Laser Mode** while the controller is idle.
5. Select **Disconnect** before connecting LightBurn to the same machine. This closes and disposes the serial port. It does not reset the controller, so any feed, rapid, or spindle/laser override set in MillBeam stays active; see [Feed, rapid and spindle overrides](#feed-rapid-and-spindle-overrides).

The **Simulator** selection opens no serial port. Its badge remains clearly marked SIMULATOR. Use it to explore and check the interface without hardware. Each simulator connection starts a fresh demo session; a physical controller retains its own settings and stored offsets. The simulator also reports overrides, accessory state, and input pins, and has a simulated touch plate at machine Z −40 mm. A fresh session starts 25 mm above it, so the default 25 mm maximum probe travel just reaches it and a shorter travel shows the ALARM:5 failure path. Jogging Z down to the plate lights the **P** pin chip.

## G-code workspace

Open **Settings → Graphics driver** to choose **Auto-select**, **DirectX 9**, **DirectX 11**, **OpenGL Core Profile**, or **DirectX 12 (experimental)** for the 3D viewer. DirectX 9 is the default. Auto-select tries DirectX 11 first. Click **Apply** to switch immediately and remember the choice on this PC. Once a toolpath is open, **Active renderer** shows which driver drew it. If the viewer needs a fallback, Settings explains why.

On supported NVIDIA systems, **Use fixed refresh for MillBeam** can help when windowed G-SYNC slows the pointer while MillBeam is active. It saves a refresh override for MillBeam.exe. Restart MillBeam to apply it. **Restore driver default** returns the application to its inherited NVIDIA refresh setting. Settings directs you to NVIDIA Control Panel if another profile already manages the application.

In the 3D viewer, **Color by Z** shades cutting moves from violet at the lowest cutting height to teal at the highest. At a crossing the stroke closest to the camera is visible. The scale uses cutting moves only, so a high rapid retract does not wash out differences in cutting depth. Clear the checkbox to see every pass in cyan.

1. Choose **Import G-code**, drop one file into the window, or choose **Load example**. Importing and preview playback work offline and never send commands to a machine. Supported file filters are `.nc`, `.gcode`, `.tap`, and `.ngc`; plain text can also be imported. The **×** at the right of the file name closes the file: it stops the preview, unloads the toolpath, clears **Work zero & tool checked**, and returns the panel to **No file loaded** and **Import a file to begin**. The console records `[Job] name closed. No machine command sent.` Closing a file sends nothing to the controller. It is unavailable while a file is importing, while another operation is running, and during a job.
2. Inspect the path. Left- or middle-drag to orbit, right- or Shift + middle-drag to pan, and scroll to zoom at the cursor. By default rolling forward zooms out. **Reverse wheel zoom** switches the direction. **F**, **F6**, or a middle double-click fits the job. **Home** restores the fitted isometric view. While **Keyboard jog** is off, the **arrow keys** orbit in 15° steps. While it is on, the arrow keys jog the machine instead (see [Keyboard jogging and hold-to-jog](#keyboard-jogging-and-hold-to-jog)); **Home**, **F**, and **F6** still act on the view. **Ctrl + Shift + middle-drag** fits a box. **Shift + Alt** with a vertical left, middle, or right drag rotates about the screen’s horizontal, vertical, or viewing axis, respectively. The trackball follows the drag path. Near the fitted view it rotates around the projected toolpath bounds centre. On close-ups it picks the depth of a cut near the viewport centre. Sideways dragging works at Top and Bottom, and repeated drags can rotate through full turns without a pole clamp. The cube's curved arrows allow deliberate quarter-turn roll. The view cube selects faces, edges, and corners; its home control restores the isometric view. The grid fills the viewport at every pan/zoom and stays synchronized with the toolpath during interaction. Near head-on front/side views use a vertical grid plane. Play/pause and the slider preview the estimated job timeline, including feed changes and dwell. Use **−/+** to select **1/4x, 1/2x, 1x, 2x, 4x, 8x, 16x, 32x, 64x, or 128x**; each file starts at 1x. Beginning/end buttons jump through the preview. The visible time estimate stays at the programmed job speed, independent of playback speed. Travel moves remain dashed. The preview shows tool motion, not stock removal or a finished solid.
3. Connect the simulator or controller, verify the intended Milling/Laser mode, set the G54 datum, and check the tool and travel path. Check the override readouts below the viewer: MillBeam does not reset feed, rapid, or spindle overrides at Start Job. Confirm **Work zero & tool checked**, then press **Start Job**. The checkbox resets when the setup or work position changes, including after Probe Z. The controller checks the confirmed position again before dispatch. A cancelled or invalid import keeps the previous file available for preview and requires fresh confirmation before running it.
4. **Pause** requests a feed hold. **Resume** becomes available after GRBL reports a completed hold. The spindle may remain on during hold. Overrides stay available while the job runs or is held. The job's **Stop / Reset** requests feed hold, waits up to two seconds for `Hold:0`, then resets and disconnects. Closing MillBeam or disconnecting during a job asks for confirmation first. If the hold cannot be confirmed, the reset can lose machine position. A lost serial connection can leave already queued motion running.

The runner waits for individual acknowledgements in milling mode. In laser mode it can stream consecutive validated linear feed blocks within the receive capacity advertised by `$I`. It drains those replies before a tool, modal, dwell or program-end command. Controllers without a reported buffer size use individual acknowledgements. The progress bar counts accepted commands. **Complete** requires acknowledged output shutdown and a subsequent Idle report. While a job owns the controller, it disables other commands and the viewer follows reported work coordinates.

Offline preview assumes a starting work position of `(0,0,0)`. Before running, the controller uses the reported work position and checks the path against configured axis travel (`$130`–`$132`). With homing enabled it accounts for the G54 offset and the firmware's homing-origin convention. With homing disabled it can check only each axis's span because the physical origin is unknown. Stock, clamps and fixtures still require operator inspection. The preview refreshes its timing when the controller supplies new motion settings. It uses per-axis rates (`$110`–`$112`), acceleration (`$120`–`$122`), junction deviation (`$11`), arc tolerance (`$12`), and dwell. It models the stock GRBL 1.1 planner with continuous input and 100% overrides. USB delays, step rounding and operator pauses can change the elapsed time. Offline preview uses programmed feed and a 1,000 mm/min rapid estimate at constant speed. A single dwell can be up to 3,276.75 seconds on stock GRBL. Split longer waits across multiple G4 commands.

Large files load and validate in the background; **Cancel import** replaces the import button while loading. On supported graphics hardware, the viewer retains toolpaths on the GPU. Large jobs can use a precomputed, bounded-error cut path when zoomed out. Zooming selects finer detail or the original geometry. Travel moves remain dashed. Direct3D 11, Direct3D 12, and OpenGL draw the view cube and toolpath together from the same camera on every frame. The existing adaptive CPU renderer remains available for unsupported hardware or views requiring greater coordinate precision; it sizes the bitmap for the display and refines dense previews after movement. The full source commands, machining coordinates, feed rates, and estimated timeline remain unchanged. Controller updates and console output are batched so a long run does not fill the UI queue. Diagnostic history is bounded; if the display queue overflows, the log reports omitted entries.

File jobs support `G0/G1`, XY-plane `G2/G3` arcs (I/J or signed R, including helical Z), `G17`, `G20/G21`, `G90/G91`, `G94`, `G54`, `G4 P...`, `F/S`, `M3/M4/M5`, `M8/M9`, and terminal `M2/M30`. Every arc needs an X or Y endpoint, including full circles. Use I/J offsets for semicircles and near-semicircles. `G40/G49/G80` are accepted only as startup cancellations. A single startup tool declaration (`T0` through `T255`) is retained as GRBL metadata; it does not physically change a tool. Repeating that tool number is allowed; selecting another tool requires separate per-tool files.

An initial `T1 M6` (or `T1` followed by `M6`) is treated as manual tool setup. Install the indicated tool before starting and confirm the existing setup checkbox, which names that tool. The import message, File details, and console identify the manual setup; `M6` is removed from the transmitted commands because GRBL does not perform tool changes. Only one initial `M6` is accepted, before any motion command or spindle/coolant activation, with no other commands in its block apart from `T` and a line number. Later or repeated tool changes are rejected. The original file and source line numbers remain intact.

Declare units and positioning before movement, feed before cutting moves, and speed before enabling output. Temporary G92/tool-length offsets must already be zero at job start. Other unsupported commands, canned cycles, planes/work systems, offset writes, expressions, and malformed input are rejected with a source line. File imports are limited to 128 MiB, 5,000,000 source lines, 5,000,000 preview segments, and GRBL's 79-character command limit. Job duration itself has no 12-hour limit; file size and move count determine resource use. An invalid or cancelled import leaves the previously loaded file available.

The included example has spindle/laser output off, but **Start Job still commands motion**. Use the Simulator for initial review. The simulator checks job sequencing and controls, not real machining time, cut quality, or physical stopping behavior.

## Live feed, spindle and input pins

The two-row strip under the preview controls in the 3D Toolpath card shows values from GRBL's status reports, which MillBeam requests about twice a second while connected. Every readout and chip has a fixed size, so changing values never move the viewer or other controls.

- **Feed** is the feed rate GRBL reports, after the feed override, in mm/min or in/min following the **Units** button.
- **Spindle** (**Power** in Laser Mode) is the reported `S` value after the spindle/laser override, for example `S 1,000`. It has no rpm unit because GRBL scales `S` against `$30`, the maximum S for full output. The tooltip shows `$30`, the last reported spindle or laser state (M3, M4, or off), and coolant (flood, mist, or off).
- **Pins** shows eight chips in GRBL's order: **X**, **Y**, and **Z** limit switches, **P** probe, **D** safety door, **H** feed hold, **R** soft reset, and **S** cycle start. A triggered limit switch or open door is red, a closed probe circuit is teal, and a pressed hold, reset, or start input is amber. Grey means not active. Each chip's tooltip names the input and its state. GRBL omits the pin field while no input is active; inputs that your controller board or firmware build does not have are never reported.

Feed, `S`, and the pins come only from a status report less than two seconds old. Disconnected, stale, or not yet reported values show **—**, and the pin chips are drawn faint as unknown, never as "not triggered." Right after an alarm or during homing they can show unknown until the next report. The chips display what the controller reports; they are not an interlock. Test limit switches and the probe circuit on the machine.

## Feed, rapid and spindle overrides

The same strip holds GRBL's real-time overrides:

- **Feed:** **−10**, **−1**, **+1**, **+10**, and **↺** (back to 100%). The feed override scales G1/G2/G3 feed moves immediately, including moves GRBL has already queued. GRBL limits it to 10–200%.
- **Rapid:** **25%**, **50%**, and **100%** scale G0 rapid moves. The button matching the reported rapid override is highlighted.
- **Spindle** or laser power: **−10**, **−1**, **+1**, **+10**, and **↺** scale `S` immediately, 10–200%. In Laser Mode this scales laser power.

The percentages between the buttons are the values GRBL reports, not a count of clicks. GRBL includes them only every few status reports, so they can show **—** for a few seconds after connecting; after a change they update with the next report.

Each click sends exactly one GRBL real-time byte (`0x90`–`0x97` or `0x99`–`0x9D`); nothing is queued for later or retried. Like jog cancel, overrides bypass the command queue, so they work during a running or paused job, jogging, homing, and feed hold. MillBeam writes the byte between whole job lines. The console records each one, for example `> [Feed override +10% / 0x91]`. The buttons are available while connected, after the connection handshake completes. If the byte cannot be written, the serial link is treated as lost and the connection closes.

MillBeam never changes overrides by itself. It does not restore 100% on connect, at Start Job, or after a job, so an override set during one job still applies to the next. Check the readouts before starting. GRBL itself returns all three overrides to 100% after a reset, including **STOP / RESET**, and at power-up. GRBL does not apply the feed or rapid override to `$J=` jogs, including hold-to-jog, or to homing. The job time estimate and preview timeline still assume 100%.

**Disconnect** and a lost connection do not reset overrides either: GRBL keeps them while the port is closed. Another sender that does not reset the board when it opens the port, such as LightBurn on a board without auto-reset, then runs at the remaining percentages until the controller is reset or powered off. When the last reported values are not all 100%, the closing message in the console lists them. To hand over at 100%, press **↺** for feed and spindle and **100%** for rapid before disconnecting.

## GitHub updates

Download the Windows build from [MillBeam releases](https://github.com/BigUziHert/MillBeam/releases). Extract the portable ZIP to a writable folder and run `MillBeam.exe`. Older versions without an update button need this one-time manual upgrade.

Disconnect the controller, then click **Check for updates** at the bottom right. The window shows your installed version and checks GitHub. **Include development releases (dev)** is selected for development builds. Clear it to check stable releases only. Choose **Download update** to fetch the newer executable and verify its size and GitHub SHA-256 digest. You can close the update window and keep working. Reopen it during the same session and choose **Restart and install** when ready. Switching channels or quitting MillBeam discards the staged download.

Unsigned portable builds can update directly from GitHub without a code-signing certificate. The installer checks the executable’s product and release version before replacement. An installation that already carries a Windows signature also requires a valid replacement signed with the same publisher key.

The installer waits for this MillBeam process to close, replaces the executable in the same folder, and restarts disconnected. It keeps the prior executable as `MillBeam.exe.previous` and restores it if replacement or immediate startup fails. It does not write machine settings, change the datum, reconnect, or resume movement. The update button stays disabled while a controller is connected so the update window cannot cover motion or stop controls.

Keep the executable named `MillBeam.exe` in a folder your Windows account can write to. Updates from a ZIP preview, read-only directory, symbolic link, or `dotnet MillBeam.dll` development launch are unsupported; extract or download the portable build instead. Network/checksum failures leave the installed app unchanged and appear in the update window. Helper diagnostics are saved under `%LOCALAPPDATA%\MillBeam\Updates`.

### Building and publishing updates

The Windows desktop workflow runs controller and updater tests, builds the self-contained Windows x64 executable, and smoke-tests the final file with its embedded GPU library. A successful build for the current `dev` commit publishes a GitHub prerelease with the tested executable, portable ZIP and checksums. The workflow verifies the uploaded asset sizes and SHA-256 digests before publishing. It uses the repository’s GitHub Actions token and requires no signing certificate. [Windows desktop workflow](https://github.com/BigUziHert/MillBeam/actions/workflows/windows-desktop.yml)

To publish a stable version, set the desktop project's three-part `Version` and push a matching `vX.Y.Z` tag. Stable releases exclude the development suffix. Increase the base version for the next development cycle after a stable release: versions compare numerically, and a stable version is newer than development builds of the same base. Pull requests run validation without publishing. No GitHub login or token is needed inside MillBeam; it reads this public repository's releases.

## Modes and verification

| Setting | Milling | Laser |
| --- | ---: | ---: |
| `$32` laser mode | 0 | 1 |
| `$120` X acceleration | 300 | 1000 |
| `$121` Y acceleration | 300 | 1000 |
| `$122` Z acceleration | 300 | 300 |

Accelerations are in **mm/s²**. The laser X/Y value of 1000 is the user's selected trial value, not a claim of manufacturer validation.

The four settings are sent individually, waiting for each acknowledgement. The controller is read back before the app reports success. Laser Mode also sends `G10 L2 P1 X0 Y0 Z0`, reads `$#`, and verifies the stored G54 offset is zero. A rejected command stops the operation; the console shows the error and the app refreshes the actual state when communication remains synchronized. A partial switch is reported as incomplete. The displayed mode follows actual `$32` readback; hover over the mode indicator to see all four actual values. A mixed or unverified profile is identified in the existing mode indicator and console.

The app never saves an old milling datum for later restoration. Returning to Milling Mode applies its settings without restoring a datum. Mode switching does not factory-reset the controller or overwrite travel, steps/mm, homing, soft limits, or hard limits. It turns the tool output off before applying mode changes.

## Work datum and homing

These controls are shared by both modes:

- **Set Work** selects G54 and uses `G10 L20 P1 X0 Y0 Z0` to make the current position work zero. It does not move the axes.
- **Clear Work** clears the stored G54 offset with `G10 L2 P1 X0 Y0 Z0`, verifies it, and refreshes coordinates. Clearing an offset does not move the machine to zero.
- **Probe Z** sets only the G54 Z offset from a touch plate; X and Y work zero are kept. It opens a settings dialog first and moves nothing until **Start probe**. See [Z probe and touch plate](#z-probe-and-touch-plate).
- **Home** sends `$H`. It physically moves the axes through the configured homing cycle. It does not set, clear, or restore a datum afterward. Homing must already be enabled/configured in the controller.
- **Work** turns tool output off, selects G54 and checks the travel envelope. Set **Clearance Z (mm)** above all stock and fixtures in the return path. The initial value is 5 mm relative to work zero. For an XY traverse the tool first rises to that height if needed, moves XY to zero, then lowers Z to zero. Each stage waits for Idle and verifies the reported position. Vertical and horizontal moves use their respective Z and XY feeds.
- **Unlock** appears during Alarm. It sends `$X` after confirmation. Unlocking can clear the alarm when homing is disabled. Verify machine position and work zero after a reset or alarm.

Entering Laser Mode clears G54 once as part of that operation. You may intentionally set or clear a datum afterward in either mode. The stored G54 readout is separate from the active work-coordinate readout: G92 and tool-length offsets can also affect the latter. The application uses the controller's WCO to derive work coordinates, rather than assuming G54 is the only offset. Positions use the units selected in MillBeam, independently of the controller's `$13` report units. Unknown or invalidated coordinates display a dash until fresh data arrives.

## Z probe and touch plate

**Probe Z** sits beside Set Work and Clear Work and has the same requirements: a connected controller with a fresh Idle status and no other operation running. It uses GRBL's `G38.2` probe cycle with a conductive touch plate and the probe input.

1. Place the plate on the stock under the bit and attach the probe clip to the bit. Position the bit a short distance above the plate.
2. Click **Probe Z**. Enter the measured **Plate thickness**. The field is empty until you enter a value: MillBeam assumes no default thickness, because a wrong value offsets work zero by the difference. Check **Max probe travel** (default 25 mm), **Probe feed** (default 50 mm/min), and **Retract** (default 5 mm). Fields use the current display units. Accepted ranges are 0–100 mm thickness, 1–200 mm travel, 1–1,000 mm/min feed, and 0.5–50 mm retract; inch mode shows the equivalent limits. **Start probe** is enabled only when every field is valid, and the line beside it summarizes the move, for example "Moves down at most 25 mm at 50 mm/min, then retracts up to 5 mm."
3. Test the wiring with the **Probe input** indicator, which reads the controller's latest status five times a second. Touch the plate to the bit: it should change from **not triggered** to **TRIGGERED** and back. **unknown** means the controller is disconnected or no fresh status has arrived.
4. Press **Start probe**. The dialog closes before anything moves, so **STOP / RESET** stays reachable. If the controller stopped being ready while the dialog was open, nothing is sent, not even `M5`. **Cancel**, Esc, or closing the dialog sends nothing.
5. After success, remove the clip and plate before cutting.

Keep **Max probe travel** only slightly longer than the gap to the plate. If the clip is not attached, the plate is missing, or the circuit is broken, contact is never detected: the bit keeps moving down at the probe feed for the full maximum travel, into the plate or stock, before GRBL stops with ALARM:5. A slow probe feed stops closer to the contact point; GRBL reports the position where the input triggered.

MillBeam first sends `M5` to switch the spindle or laser off, then `G21 G90 G94 G54`, and reads `$G`, `$#`, and status. It refuses without moving unless the controller is at a fresh Idle in G54, temporary G92 and tool-length offsets are zero, and the probe input is not already reported triggered. The downward path is checked against the configured Z travel (`$132`), using the homing convention when homing is enabled, like a job. It then sends `G38.2 Z… F…` to at most Max probe travel below the starting height; the state shows Run while the bit moves. GRBL runs the probe no faster than the Z maximum rate (`$112`), even when Probe feed is higher; MillBeam allows for that when waiting for the cycle to end, and the console shows the feed and deadline it used. GRBL stops at contact and reports the trigger position. MillBeam checks that this point lies on the commanded vertical path and sends `G10 L2 P1 Z…`, so the contact point becomes work Z = plate thickness and the surface under the plate becomes work Z zero. It reads `$#` back to verify the new G54 Z and that G54 X/Y are unchanged. It then retracts with `G0` by Retract above the contact point, never higher than where the probe started, and verifies the position. The message reads "Z probed: work Z zero set from the … mm plate; retracted … mm. Remove the probe clip and plate before cutting." **Work zero & tool checked** is cleared, and G21, G90, G94, and G54 remain the active modes.

If something fails:

- Refusals before motion explain the cause: "The probe input is already triggered. Check the clip and plate before probing.", "Clear temporary G92 and tool-length offsets before probing.", a stale or non-G54 state, or a probe path outside configured Z travel.
- **ALARM:5** means the bit reached Max probe travel without contact; it stays at that depth. **ALARM:4** means GRBL found the probe input already closed and did not move. Work zero is unchanged and the message reads "The probe cycle ended with ALARM:5 (…) Work zero was not changed. Check the probe clip and plate, then unlock the alarm." The controller stays connected in Alarm. Check the clip, plate, and wiring, then press **Unlock**, which replaces Work during Alarm and asks for confirmation before sending `$X`. Jog Z up before trying again.
- GRBL 1.1 still acknowledges the probe block with `ok` after its alarm. MillBeam waits for that reply before reading the controller again, so it cannot be taken as another command's acknowledgement. If it does not arrive within the command timeout, MillBeam closes the connection; reconnect and check the machine.
- If GRBL reports no contact position or a contact point off the probe path, MillBeam stops without changing work zero. If the G54 readback after `G10` does not match, it stops and asks you to check the work offsets. In these cases the bit is not retracted and stays at the plate: jog Z up before removing the plate.
- **STOP / RESET** aborts probing like any other motion. A reset while the bit moves can raise ALARM:3 and lose position.

The four dialog values are saved when you press Start probe and prefilled next time. The plate thickness is remembered once entered; update it whenever you change plates.

## Millimetres and inches

The **Units** button sits between the mode indicator and connection badge at the top. It switches coordinate readouts, G54 offset, XY/Z step distances, feed rates, the live feed readout, the probe dialog fields, and labels between millimetres and inches. The choice is saved for the next start. Coordinate readouts and custom numeric inputs convert using exactly 25.4 mm per inch. A preset explicitly selected from any of the four dropdowns switches to its paired native preset, in either direction:

- **XY Step and Z Step:** 1 mm ↔ 1/32″; 2 mm ↔ 1/16″; 3 mm ↔ 1/8″; 6 mm ↔ 1/4″; 13 mm ↔ 1/2″; 25 mm ↔ 1″; 50 mm ↔ 2″.
- **XY Feed and Z Feed:** 125 mm/min ↔ 5 in/min; 300 ↔ 12; 500 ↔ 20; 1000 ↔ 40; 1500 ↔ 60; 2000 ↔ 78, with the same units throughout.

Selecting a paired preset changes the actual distance or speed used by subsequent moves to match that displayed preset. Switching back restores the original paired option. Typed custom values preserve their exact physical distance or speed without snapping or cumulative rounding, even when the typed number equals a preset. Dropdown selection and custom entry remain distinct; XY and Z keep independent values and choices. Switching units does not move the machine or write controller settings, and a paused jog retains its original target and feed.

GRBL communication and internal coordinates remain in millimetres. Jog and Work commands explicitly use `G21`; inch entries are converted before sending. The requested acceleration settings remain in mm/s². The command console shows raw controller messages and sends raw G-code: the Units button does not rewrite console commands or change their `G20`/`G21` modal meaning.

## Jogging, stopping, and connection loss

Jogging uses GRBL 1.1 `$J=` incremental commands with explicit millimetres and feed in mm/min after converting any inch input. The XY pad has eight directions, including all four diagonals. Set the **XY Step** and **XY Feed** before selecting a direction. A diagonal sends one coordinated move: each selected axis travels the full XY step (for example, a 1 mm upper-right jog moves X+1 and Y+1, with a path length of about 1.414 mm). The feed is speed along that diagonal path. Z stays unchanged.

The separate Z arrows use **Z Step** and **Z Feed**, independently of XY. Both metric step menus offer **1, 2, 3, 6, 13, 25, and 50 mm**. Both inch step menus offer **0.03125″ (1/32″), 0.0625″ (1/16″), 0.125″ (1/8″), 0.25″ (1/4″), 0.5″ (1/2″), 1″, and 2″**. Fractional presets show their decimal and fraction in both the open menus and the selected fields when closed. Custom positive decimal entries, including 0.1 mm, remain supported. Unit switching pairs dropdown-selected presets as described above and preserves exact physical values for typed custom entries.

Both XY and Z feed presets are **125, 300, 500, 1000, 1500, and 2000 mm/min** in metric mode, and **5, 12, 20, 40, 60, and 78 in/min** in inch mode. Feed menus show whole numbers. Both sets initially select the **1 mm** step and **500 mm/min** feed presets. Switching units immediately after launch pairs these to **0.03125″ (1/32″)** and **20 in/min**, and switching back restores the metric defaults. Retyping a default number makes it a custom value with exact physical conversion. Changing one set does not change the other. **Stop** sends the real-time byte `0x85`; it also ends a hold-to-jog, and Esc does the same while a jog is running. Each arrow has an axis/direction tooltip. A click shorter than 350 ms is one step; holding an arrow longer jogs continuously until release (see [Keyboard jogging and hold-to-jog](#keyboard-jogging-and-hold-to-jog)). Diagonal pause/resume retains both original machine-axis targets and the original feed, and verifies the stopped position lies on the original path before resuming.

**Pause** stops the current arrow-button jog while retaining its original destination and feed in the app. It waits for the controller to report a stopped position before offering **Resume**. Pressing Resume explicitly moves the remaining distance to that original destination; it does not repeat the whole step. If the jog already finished, no Resume action remains. Pausing does not reset or disconnect the controller and never resumes automatically.

GRBL's jog cancel discards the controller's remaining jog movement; a normal feed-hold does not preserve it either. This app therefore implements pause by sending jog cancel, recording the confirmed stopped machine position, and issuing a new absolute machine-coordinate jog only when Resume is pressed. The saved target is for the current session only. This follows GRBL's [documented jog cancellation and machine-coordinate behavior](https://github.com/gnea/grbl/wiki/Grbl-v1.1-Jogging).

While a jog is paused, other motion, mode changes, datum changes, and mutating console commands are blocked. **Stop** discards the paused target and allows other actions again. Reset, disconnect, communication failure, or unexpected position/state changes also invalidate the saved jog. Resume checks the stopped position again before moving. Pause applies to arrow-button and keyboard step jogs; it does not pause a hold-to-jog, Probe Z, Home, Work, or motion sent through the command console.

The always-visible **STOP / RESET** button sends GRBL's real-time soft reset (`0x18`), bypassing the pending-command queue. This aborts the operation and can invalidate machine position; home again when necessary. It is a software control dependent on the computer and serial link. Use the machine's physical emergency stop in an emergency. Disconnecting is a port-release action, not an emergency stop.

Mode and datum changes require a connected controller with a fresh Idle status. Homing may also be initiated from Alarm so an unhomed controller can recover. The app serializes operations and will not queue additional mode changes or jog clicks behind a pending operation. On acknowledgement timeout, it closes the connection instead of risking a late `ok` being assigned to a different command. Reconnect to read the actual controller state. Disconnection or a software stop during a multi-command switch leaves it incomplete; inspect the readback after reconnecting before applying a profile again.

## Keyboard jogging and hold-to-jog

Every XY and Z arrow distinguishes a tap from a hold. Releasing within 350 ms is one ordinary step with the selected step and feed, exactly as a click always was. Holding longer starts a continuous jog in that direction at the **XY Feed**, or the **Z Feed** for the Z arrows, which stops when you release. A deliberately slow click is therefore a short continuous jog, not a step. A held diagonal moves along the diagonal at the selected feed. The jog also stops if the pointer slides off the held button, the button loses mouse capture, or another window becomes active. While the mouse holds an arrow it cannot reach other controls; releasing stops the jog, and Esc works during a hold.

The **Keyboard jog** toggle to the right of the Z arrows turns on jogging from the keyboard. It is off by default, highlighted amber with **On** when enabled, and remembered between sessions.

| Key | Jog |
| --- | --- |
| ← / → | X− / X+ |
| ↑ / ↓ | Y+ / Y− |
| Page Up / Page Down | Z+ / Z− |

Keys follow the same tap and hold rules. One key jogs at a time; diagonals are available on the pad only. Auto-repeat is ignored. Keys act only while the MillBeam main window is active, without Ctrl, Alt, or the Windows key (Shift is allowed), while focus is not in a text box, an editable jog step or feed field, or an open drop-down list, and only when a jog could start: connected, fresh Idle, no other operation, and no paused jog. Otherwise the key is ignored silently, without an error. While the toggle is on, these keys are taken before other controls even when no jog can start: the arrow keys no longer orbit the 3D view, move the preview slider, or move focus. **Home**, **F**, and **F6** still act on the view. Releasing the key always stops its jog, whatever the focus or modifiers; turning the toggle off while a key is held also releases it.

**Esc** works from any focus, with or without Keyboard jog. While connected, with a step jog, hold, paused jog, or pending press active, it does the same as the jog panel **Stop** (`0x85`), so it also discards a paused jog's saved target. During a file job it does nothing; use the job controls.

A hold runs as one operation: other controls are disabled as for a normal jog, and **Pause** does not apply. MillBeam streams short `$J=G91 G21 …` segments, each about 0.2 s of travel, and keeps only a bounded lead queued in GRBL. It requests a status report every 200 ms and tops up the lead after each one; the background status poll pauses during the hold so that every report can refill it. The lead is the larger of about 0.5 s of travel and 0.25 s of travel plus 1.2 times the braking distance at the slowest acceleration of the moving axes (`$120`–`$122`) plus one segment. GRBL's maximum rates (`$110`–`$112`) cap the speed used for this sizing. The console records the plan when the hold starts, for example `Continuous jog X+ at 500 mm/min: 1.667 mm segments, at most 4.167 mm queued, … mm of travel available.`, and then each segment. With the Milling acceleration of 300 mm/s², the lead is about 4.2 mm at 500 mm/min and 17 mm at 2,000 mm/min. With GRBL's default of 10 mm/s², 2,000 mm/min allows about 82 mm.

With homing enabled (`$22=1`), a hold stays 0.5 mm inside the machine envelope implied by `$130`–`$132`, using the same homing-origin convention as the job travel check, and ends with "Continuous jog reached the travel limit." With homing disabled the machine origin is unknown, so a hold is only limited to each moving axis's travel span from where it started; it can still reach a physical end of travel. At the boundary MillBeam refuses with "Already at the configured travel limit in this direction." and sends nothing.

Releasing marks the jog stopped under the same lock that guards segment writes, so no segment is written after the release, and sends jog cancel (`0x85`) immediately. If a segment was in transit at that moment, the cancel is repeated after its reply, and again whenever a status report still shows Jog. The hold ends only after GRBL reports Idle. If GRBL still reports Jog after the command timeout plus 5 s plus the stopping time, MillBeam sends a reset and closes the connection; machine position may be lost. A hold also stops, and reports why, if GRBL rejects a segment (for example `error:15`, jog target exceeds machine travel), leaves Idle or Jog (an alarm or safety door), reports a position off the commanded line, or ends the jog by itself.

While a key or button is held, the window confirms it every 100 ms, and only while it still sees the key or button down. If the confirmations stop for 750 ms because the window has frozen, the controller connection, which runs separately from the window, stops the jog by itself with "Continuous jog stopped: the application stopped confirming the held key/button." Detection can take up to about a second, during which the lead is still topped up; the machine then decelerates.

If MillBeam is killed, the computer crashes or sleeps, or the USB cable is pulled, no cancel can be sent. GRBL still executes the lead it has already accepted, up to the bound above along the jog direction, and then stops by itself. The bound limits the overrun; it does not prevent it. Keep holds short near clamps and fixtures, and use the machine's physical emergency stop in an emergency. **STOP / RESET** stops a hold immediately with a reset, like any other motion.

## Command console

Enter one command per submission. Replies, errors, transactions, and connection events appear in the console. Use **Save log** to export the session. The **Status Reports** checkbox includes periodic status lines in the visible console; the saved log includes them regardless. Manual commands can move the machine or enable a tool. Mutation commands require Idle. The console rejects multi-line/control-character input and factory-reset commands.

**Up** and **Down** in the command box recall earlier commands without sending them. Moving newer than the latest entry restores what you were typing, and editing a recalled command makes it the new draft. A recalled command is sent only when you press Enter or **Send**, and it then goes through the same checks as a typed one. A command is recorded when you submit it, even if the controller then rejects it, so it can be corrected. Consecutive repeats are stored once. The session keeps 100 commands, and the last 50 are saved for the next start. Keyboard jogging never takes these keys while the command box has focus.

GRBL error and alarm replies keep their code and add GRBL's description, for example `< error:20 (Unsupported or invalid g-code command found in block.)` or `< ALARM:1 (Hard limit triggered. Machine position is likely lost due to the sudden halt; re-homing is highly recommended.)`. The same text appears in rejection messages, such as "Controller rejected 'G1 X10': error:22 (Feed rate has not yet been set or is undefined.)", in "Job rejected: … No further lines will be sent.", and in the saved log. Alarm descriptions state whether machine position is likely lost (ALARM:1, ALARM:3) or retained (ALARM:2). A code GRBL 1.1 does not define is shown unchanged. During Hold, Door, and Alarm states, the state badge tooltip adds GRBL's explanation, such as "Hold complete. Ready to resume." or "Door opened. Hold (or parking retract) in progress."

Version 1.3.1 fixes clipped command-entry text by removing duplicate padding from the text-box template. It also improves the usable space in console and editable drop-down fields. This is a display fix only; controller settings and command behavior are unchanged. `$$` reads GRBL settings without modifying them.

## Saved settings

MillBeam remembers operator conveniences in `%LOCALAPPDATA%\MillBeam\settings.json`, the file that also holds the graphics driver choice, under its own `ui` entry:

- the last port that connected successfully, including the Simulator entry, preselected at startup when it is still listed;
- **Units** (millimetres or inches);
- **XY Step**, **XY Feed**, **Z Step**, and **Z Feed**: a dropdown preset is restored as that preset, through the same pairing a units change uses, and a typed value as its exact millimetres;
- **Clearance Z**;
- **Color by Z**, **Reverse wheel zoom**, **Status Reports**, and whether the console is expanded;
- **Keyboard jog**;
- the probe dialog's max travel, feed, and retract, and the plate thickness once one has been entered;
- the last 50 console commands;
- the window position, size, and maximized state.

Settings are written after a successful connect, a Units change, a Keyboard jog change, a submitted console command, and Start probe with changed probe values, and when MillBeam closes. Other changes, such as jog inputs, checkboxes, Clearance Z, and window placement, are recorded by the next of these saves. Restoring settings never connects, moves the machine, or writes controller settings. Work offsets, overrides, and GRBL settings live in the controller and are not stored here.

Loading never prevents startup. A missing or damaged file starts with the defaults, and a wrong or out-of-range value resets only that setting, using the same limits as the inputs. A saved window placement is used only if its title bar and enough of the window are on the current desktop; otherwise the window opens centred, for example after a monitor is removed. Saving replaces only the `ui` entry and keeps the graphics driver and any other keys. It writes a temporary file and then replaces `settings.json` in one step, so an interrupted save cannot leave partial JSON; a damaged file is replaced with valid settings at the next save. A file that exists but cannot be read, for example because another program has locked it, is never overwritten. If that happens at startup, MillBeam starts with the defaults, says so in the console, and saves no UI settings for the rest of the session, so the saved choices are kept even after the file can be read again. If saving fails, the console shows "[Settings] Preferences were not saved: …" once, and machine control and closing continue normally.

## Build and test from source

Requires a .NET 8 SDK on Windows. GPU rendering also requires the Visual Studio C++ x64 build tools and a Windows SDK when building from source. The build discovers these automatically and embeds the native renderer in the portable executable; end users need no additional installation. Development builds can fall back to the CPU renderer. CI and the portable release script require the GPU toolchain. Use `./publish.ps1 -CpuOnly` to create a software-only portable build. From this source folder:

```powershell
dotnet build GenmitsuControl.sln -c Release
dotnet run --project GenmitsuControl.Tests -c Release
./publish.ps1
```

The portable release is written to `release/win-x64`. `System.IO.Ports` is the only direct external package. The test executable uses controlled fake transports and a simulator; it never opens a physical COM port. A WPF UI smoke test is also available:

```powershell
./GenmitsuControl.Desktop/bin/Release/net8.0-windows/MillBeam.exe --smoke-test ./ui-test-results
./GenmitsuControl.Desktop/bin/Release/net8.0-windows/MillBeam.exe --job-ui-test ./ui-test-results/jobs
```

An opt-in performance check exercises a generated two-million-move, roughly 12-hour carving and optional local files. It records import allocations, redraw/camera timings, dispatcher responsiveness, cancellation, stale-render rejection, and bounded console behavior without connecting hardware. It also verifies continuous full-turn orbit through Top/Bottom, synchronized grid/path projection during input and resize, and grid coverage after large pans and zooms, plus 25x close inspection with pointer reversals and drag/release screenshots for supplied files:

```powershell
./release/win-x64/MillBeam.exe --performance-test ./ui-test-results/performance "C:\path\to\project.nc"
```

For sustained viewer stress, the offline endurance runner generates dense corrugated cuts, crossing paths with many travel moves, and tessellated helical arcs. Each contains about two million segments and estimates at least 24 hours of machining. The test window cycles through orbit, pan, cursor zoom, playback, and travel visibility. It never constructs a controller connection. Use a fresh results directory:

```powershell
./scripts/viewer-endurance.ps1 -Executable ./release/win-x64/MillBeam.exe `
    -ResultsDirectory ./ui-test-results/extreme-viewer -WallSeconds 600 -CaseSeconds 48 -InputHz 240
```

`WallSeconds` is real elapsed test time; the machining estimate is a separate property of the G-code. `-Files` accepts additional files with estimates of at least 24 hours. Reports include actual input rate, camera-handler duration, observed frame-publication intervals, and sampled memory. These measurements do not measure monitor FPS or physical mouse latency. Close the test window or create `stop.txt` in its results directory to stop; interrupted runs are recorded as stopped. The wrapper also enforces a process watchdog.

For a controlled comparison, use `-WaitForReady`, inspect the native test window, then create `ready.txt` in its results directory to start measurements. `-ReferenceRapids` selects the original serial rapid rasterizer in the same executable; omit it for the optimized path. Use identical inputs and verify visible GPU geometry in both runs. The readiness file alone only confirms that the empty viewer was inspected.

To exercise a constrained CPU budget, add `-LogicalProcessors 2 -WaitForReady`; the wrapper limits only its test child and configures the .NET worker budget before startup. Add `-ForceCpu` to test the software-rendering fallback. These options do not emulate a particular laptop's CPU, graphics hardware, or memory speed. The reports record both settings. Process sampling and report writes run on a bounded background queue, with their overhead reported separately from UI snapshot time.

Dense previews can also retain travel geometry on the GPU during navigation. This path supports small files and up to 262,144 travel segments, including connected moves, when the graphics device, camera precision and buffer budget permit. Cuts and travel publish together for the same camera. Interactive dashes restart at each segment boundary. Moving dash boundaries and edge coverage can differ from the CPU raster; releasing input restores the exact full-resolution CPU travel image. Source commands and machining coordinates are unchanged. Jobs with fewer than 65,536 travel segments draw them in the cut surface during input. Dense layers use a second surface to preserve maximum coverage where travel overlaps. The additional known buffer budget is capped at 64 MiB; driver and device allocations are extra.

Other travel geometry uses the CPU raster. For at least 65,536 travel segments, machines exposing up to four logical processors use a smaller travel bitmap during navigation: 640 pixels on one or two processors, 960 on three or four. Cut paths retain full GPU resolution; travel edges can look softer during movement and return to full resolution when input stops. `-CpuRapids` disables the optional GPU travel path while preserving this adaptive bitmap policy for same-executable comparisons. `-FullResolutionRapids` disables both GPU travel and the temporary bitmap limit. Reports distinguish the displayed travel source, GPU eligibility, buffer budget, and exact settled resolution.

The fast-drag check covers wide sweeps across 70% of the viewport, sharp reversals, repeated release/re-grab, and 25x zoom. It drives the shared pointer controller with real WPF mouse capture at absolute wall-clock positions, rather than advancing the camera by a fixed amount per delivered event. It tests the built-in pocket example and three two-million-segment fixtures without constructing a controller. Use a fresh output folder:

```powershell
./release/win-x64/MillBeam.exe --fast-drag-test ./ui-test-results/fast-drag --phase-seconds 3
```

`--file "C:\path\to\project.nc"` tests only the supplied file. `--legacy-interaction-scheduling` selects the previous compositor and focus-completion policy in the same executable. `--force-cpu` exercises software fallback. `--wait-for-ready` waits for `ready.txt`; `stop.txt` or closing the window ends the run. Reports include publication gaps, angular lag, first-publication delay after a grab, visual rebuilds, timer restarts, and exact final-camera settlement. This is synthetic pointer-controller input, not injected OS mouse input; composition callbacks and publication intervals do not measure monitor FPS.

During captured dragging with fully GPU-rendered geometry, the cut surface can wait briefly for the compositor using a requested one-millisecond lock timeout. A paired GPU travel surface remains nonblocking, and a busy surface retries on the next composition. Views with CPU-rendered travel lines keep both publication locks nonblocking. Actual elapsed wait can exceed the requested timeout because of operating-system scheduling. Noncaptured interaction and final settlement retain zero-timeout locking. For cut-only files within GPU precision limits, orbit-focus completion runs at input priority so queued pointer updates do not delay it. Files with travel lines and software rendering retain the previous focus priority. Wheel input has a 350 ms settling delay. The idle-detail timer cannot settle a held drag.

The smoke test connects to the simulator, operates the actual UI buttons through mode and datum changes, errors and mismatched settings, jogging, pause/resume, cancellation, homing, Work return, stop, and disconnect. It also checks branding, icon resources, the single disconnected badge, and complete-control visibility at normal, maximized, and compact sizes, and saves preview PNGs and logs before closing. Hardware verification with the user's controller is still required; automated tests do not establish physical stopping performance, a collision-free return path, or validate the selected acceleration on the machine.

## Protocol references

- [GRBL 1.1 interface and send-response protocol](https://github.com/gnea/grbl/wiki/Grbl-v1.1-Interface)
- [GRBL 1.1 commands, coordinate parameters, and real-time controls](https://github.com/gnea/grbl/wiki/Grbl-v1.1-Commands)
- [GRBL 1.1 jogging](https://github.com/gnea/grbl/wiki/Grbl-v1.1-Jogging)
- [GRBL laser mode](https://github.com/gnea/grbl/wiki/Grbl-v1.1-Laser-Mode)
- [GRBL 1.1 error, alarm, and setting code tables](https://github.com/gnea/grbl/tree/master/doc/csv)

The application is an independent controller utility and is not an official Genmitsu or LightBurn product.
