using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using GenmitsuControl.Core;

namespace GenmitsuControl.Desktop;

public partial class MainWindow
{
    /// <summary>Exercises the actual job workspace and its simulator, without opening any serial port.</summary>
    internal async Task RunJobUiSmokeTestAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var checks = new List<string>();
        void Assert(bool condition, string description)
        {
            if (!condition)
            {
                Capture("MillBeam-job-failure.png");
                throw new InvalidOperationException("Job UI check failed: " + description);
            }
            checks.Add("PASS " + description);
            File.WriteAllLines(Path.Combine(folder, "job-ui-smoke-results.txt"), checks);
        }

        async Task WaitUntil(Func<bool> condition, string description, int timeoutSeconds = 15)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(40);
            RenderState();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert(condition(), description + (_localError is null ? "" : " [" + _localError + "]"));
        }

        void Click(Button button)
        {
            Assert(button.IsEnabled, (button.Name.Length > 0 ? button.Name : button.Content) + " is enabled before click");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        Rect Bounds(FrameworkElement element, Visual ancestor) =>
            element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

        void AssertJobActionsStayPut(Rect[] reference, string state)
        {
            UpdateLayout();
            var buttons = new[] { StartJobButton, PauseJobButton, StopJobButton };
            for (int i = 0; i < buttons.Length; i++)
            {
                var current = Bounds(buttons[i], Viewport);
                Assert(Math.Abs(current.X - reference[i].X) <= 0.5 && Math.Abs(current.Y - reference[i].Y) <= 0.5
                    && Math.Abs(current.Width - reference[i].Width) <= 0.5 && Math.Abs(current.Height - reference[i].Height) <= 0.5,
                    $"{state}: {buttons[i].Name} stays in its running position ({reference[i]} -> {current})");
            }
        }

        void AssertLayout(string state)
        {
            FitLayout();
            UpdateLayout();
            var controls = new FrameworkElement[]
            {
                BrandLogo, ConnectionBadgeBorder, PortPicker, ConnectButton, DisconnectButton,
                MillingButton, LaserButton, JogPad, ZJogPad, DistancePicker, ZDistancePicker,
                FeedPicker, ZFeedPicker, PauseJogButton, CancelJogButton, SetDatumButton,
                ClearDatumButton, WorkButton, HomeButton, JobViewer, ImportJobButton,
                JobFileName, JobStateText, JobMessageText, WorkZeroCheck, StartJobButton,
                PauseJobButton, StopJobButton, JobProgressBar, JobLineText, JobElapsedText,
                PreviewSlider, PreviewPlayButton, PreviewSlowerButton, PreviewFasterButton, PreviewSpeedText,
                PreviewStartButton, PreviewEndButton, PreviewTimeText, ConsoleCard, StopButton, UpdatesButton,
                CloseJobButton, KeyboardJogToggle, ProbeZButton, LiveStatusStrip, LiveFeedText, LiveSpindleText,
                FeedOverrideText, SpindleOverrideText
            }.Concat(OverrideButtons).Concat(PinChipBorders);
            foreach (var control in controls)
            {
                var bounds = Bounds(control, Viewport);
                Assert(control.IsVisible && bounds.Width > 1 && bounds.Height > 1
                    && bounds.Left >= -0.75 && bounds.Top >= -0.75
                    && bounds.Right <= Viewport.ActualWidth + 0.75 && bounds.Bottom <= Viewport.ActualHeight + 0.75,
                    $"{state}: {control.Name} is inside the viewport");
                for (DependencyObject? ancestor = VisualTreeHelper.GetParent(control);
                    ancestor is not null && ancestor != this; ancestor = VisualTreeHelper.GetParent(ancestor))
                {
                    if (ancestor is not FrameworkElement parent || parent.ActualWidth <= 0 || parent.ActualHeight <= 0) continue;
                    if (!parent.ClipToBounds && parent is not Border) continue;
                    var inside = Bounds(control, parent);
                    Assert(inside.Left >= -1 && inside.Top >= -1 && inside.Right <= parent.ActualWidth + 1
                        && inside.Bottom <= parent.ActualHeight + 1,
                        $"{state}: {control.Name} fits its {parent.GetType().Name} ancestor ({inside}; {parent.RenderSize})");
                }
            }
            foreach (var input in new[] { DistancePicker, FeedPicker, ZDistancePicker, ZFeedPicker })
            {
                DependencyObject? ancestor = VisualTreeHelper.GetParent(input);
                while (ancestor is not null && ancestor is not Grid) ancestor = VisualTreeHelper.GetParent(ancestor);
                Assert(ancestor is Grid, $"{state}: {input.Name} has a layout grid");
                var grid = (Grid)ancestor!;
                var inside = Bounds(input, grid);
                Assert(inside.Left >= -0.75 && inside.Top >= -0.75 && inside.Right <= grid.ActualWidth + 0.75
                    && inside.Bottom <= grid.ActualHeight + 0.75 && input.ActualHeight >= 32,
                    $"{state}: {input.Name} fully fits its input grid ({inside}; {grid.RenderSize})");
                if (VisualTreeHelper.GetParent(grid) is FrameworkElement gridParent)
                {
                    var slot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(grid);
                    var allocated = Bounds(input, gridParent);
                    Assert(allocated.Top >= slot.Top - 0.75 && allocated.Bottom <= slot.Bottom + 0.75,
                        $"{state}: {input.Name} fits the height allocated to its grid row ({allocated}; slot {slot})");
                }

                var editable = input.Template.FindName("PART_EditableTextBox", input) as TextBox;
                Assert(editable is { IsVisible: true } && editable.Text.Length > 0,
                    $"{state}: {input.Name} exposes its visible numeric text editor");
                var host = editable!.Template.FindName("PART_ContentHost", editable) as ScrollViewer;
                var presenter = host is null ? null : Descendants<ScrollContentPresenter>(host).FirstOrDefault();
                Assert(presenter is not null, $"{state}: {input.Name} exposes its editable text viewport");
                var textViewport = Bounds(presenter!, editable);
                var first = editable.GetRectFromCharacterIndex(0);
                var last = editable.GetRectFromCharacterIndex(editable.Text.Length - 1, true);
                Assert(!first.IsEmpty && !last.IsEmpty && first.Left >= textViewport.Left - 0.75
                    && last.Right <= textViewport.Right + 0.75 && first.Top >= textViewport.Top - 0.75
                    && last.Top >= textViewport.Top - 0.75 && first.Bottom <= textViewport.Bottom + 0.75
                    && last.Bottom <= textViewport.Bottom + 0.75,
                    $"{state}: {input.Name} numeric glyphs fit the editable text viewport (first {first}; last {last}; viewport {textViewport})");
            }
            Assert(JobViewer.ActualHeight >= 220 && JobViewer.ActualWidth >= 380,
                $"{state}: the 3D viewer retains useful content dimensions ({JobViewer.RenderSize})");
            Assert(Bounds(JobViewer, Viewport).Height >= 140,
                $"{state}: the displayed 3D viewport remains at least 140 pixels tall");
            Assert(Bounds(StartJobButton, Viewport).Height >= 19 && Bounds(StopJobButton, Viewport).Height >= 14,
                $"{state}: job actions retain visible button heights");
            Assert(Bounds(ConsoleCard, Viewport).Bottom <= Bounds(FooterBar, Viewport).Top + 1,
                $"{state}: console stays above the persistent software stop");
        }

        RenderTargetBitmap Bitmap(FrameworkElement visual)
        {
            UpdateLayout();
            var size = visual.RenderSize;
            var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(size.Width)),
                Math.Max(1, (int)Math.Ceiling(size.Height)), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            return bitmap;
        }

        byte[] ViewerPixels()
        {
            var bitmap = Bitmap(JobViewer);
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            return pixels;
        }

        void Capture(string name)
        {
            FitLayout();
            UpdateLayout();
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(Bitmap(Viewport)));
            using var output = File.Create(Path.Combine(folder, name));
            png.Save(output);
        }

        async Task CaptureReady(string name)
        {
            FitLayout();
            UpdateLayout();
            await JobViewer.WaitForRenderAsync();
            Capture(name);
        }

        IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T matching) yield return matching;
                foreach (var descendant in Descendants<T>(child)) yield return descendant;
            }
        }

        async Task Import(string source, string name) =>
            await LoadJobAsync(() => Task.FromResult((source, name)));

        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Assert(_controller is null, "job UI smoke test begins offline");
        Assert(!StartJobButton.IsEnabled && !PreviewSlider.IsEnabled, "an empty workspace cannot start or preview a job");
        Assert(!CloseJobButton.IsEnabled && CloseJobButton.IsVisible, "an empty workspace shows Close file disabled, with nothing to close");
        AssertLayout("empty workspace");
        await CaptureReady("MillBeam-job-empty.png");

        await Import(ExampleProgram(), "pocket-example.nc");
        Assert(_program is { HasMotion: true } && JobFileName.Text == "pocket-example.nc",
            "example import populates the file and toolpath");
        Assert(_controller is null && !StartJobButton.IsEnabled && PreviewSlider.IsEnabled,
            "offline import enables preview without connecting or enabling machine motion");
        Assert(CloseJobButton.IsEnabled, "a loaded file can be closed");
        long idleRenders = UiStateRenderCount;
        await Task.Delay(350);
        RefreshControllerUi(null, EventArgs.Empty);
        Assert(UiStateRenderCount == idleRenders, "idle offline preview leaves controller controls and workspace layout alone");
        Assert(PreviewSpeedText.Text == "1x" && PreviewTimeText.Text == "Est. " + FriendlyDuration(_program!.EstimatedDuration),
            "an imported file starts at 1x with its estimated job time visible");
        AssertLayout("loaded default workspace");
        await CaptureReady("MillBeam-job-loaded.png");

        // Slider's native click-to-seek uses Track.ValueFromPoint. Exercise its actual
        // template geometry, including the thumb inset, without moving the OS cursor.
        var previewTrack = PreviewSlider.Template.FindName("PART_Track", PreviewSlider) as Track;
        Assert(PreviewSlider.IsMoveToPointEnabled && previewTrack?.Thumb is not null,
            "preview track clicks use WPF point seeking instead of page-step commands");
        foreach (double fraction in new[] { 0.17, 0.82, 0.39, 0.95, 0, 1 })
        {
            PreviewSlider.Value = fraction < 0.5 ? 0.8 : 0.2;
            UpdateLayout();
            double inset = previewTrack!.Thumb.ActualWidth / 2;
            var point = new Point(inset + fraction * (previewTrack.ActualWidth - 2 * inset), previewTrack.ActualHeight / 2);
            double mapped = previewTrack.ValueFromPoint(point);
            Assert(Math.Abs(mapped - fraction) < 1e-9,
                $"preview track position {fraction:P0} seeks there independently of the previous thumb position");
        }
        PreviewSlider.Value = 0.4;
        Slider.IncreaseSmall.Execute(null, PreviewSlider);
        Assert(Math.Abs(PreviewSlider.Value - (0.4 + PreviewSlider.SmallChange)) < 1e-9,
            "preview retains its native keyboard small-step behavior");
        Slider.DecreaseSmall.Execute(null, PreviewSlider);
        Assert(Math.Abs(PreviewSlider.Value - 0.4) < 1e-9,
            "preview keyboard steps remain reversible");
        UpdateLayout();
        previewTrack!.Thumb.RaiseEvent(new DragDeltaEventArgs((previewTrack.ActualWidth - previewTrack.Thumb.ActualWidth) * 0.2, 0)
            { RoutedEvent = Thumb.DragDeltaEvent });
        Assert(Math.Abs(PreviewSlider.Value - 0.6) < 1e-9,
            "native preview thumb dragging still follows the track distance");
        PreviewSlider.Value = 0;

        var beforeScrub = ViewerPixels();
        PreviewSlider.Value = 0.6;
        Assert(!beforeScrub.SequenceEqual(ViewerPixels()), "scrubbing visibly changes the toolpath preview marker");
        var beforePlay = PreviewSlider.Value;
        Click(PreviewPlayButton);
        await WaitUntil(() => PreviewSlider.Value > beforePlay, "preview playback advances its slider");
        Click(PreviewPlayButton);
        Assert(!_previewTimer.IsEnabled && _controller is null, "stopping preview playback leaves the application offline");
        var estimate = _program!.EstimatedDuration;
        Click(PreviewSlowerButton);
        Click(PreviewSlowerButton);
        Assert(PreviewSpeedText.Text == "1/4x" && !PreviewSlowerButton.IsEnabled, "preview starts its speed ladder at 1/4x");
        for (int speed = 0; speed < PreviewSpeeds.Length; speed++)
        {
            PreviewSlider.Value = 0;
            AdvancePreview(TimeSpan.FromSeconds(1));
            Assert(Math.Abs(PreviewSlider.Value - PreviewSpeeds[speed] / estimate.TotalSeconds) < 1e-9,
                PreviewSpeedLabels[speed] + " advances by programmed time rather than path length or timer count");
            Assert(PreviewSpeedText.Text == PreviewSpeedLabels[speed] && _program.EstimatedDuration == estimate,
                PreviewSpeedLabels[speed] + " is displayed without changing the job estimate");
            if (speed < PreviewSpeeds.Length - 1) Click(PreviewFasterButton);
        }
        Assert(PreviewSpeedText.Text == "128x" && !PreviewFasterButton.IsEnabled, "preview speed cannot exceed 128x");
        PreviewSlider.Value = 0.99;
        Click(PreviewPlayButton);
        AdvancePreview(TimeSpan.FromSeconds(estimate.TotalSeconds * 0.02 / 128));
        Assert(PreviewSlider.Value == 1 && !_previewTimer.IsEnabled && _controller is null,
            "128x playback clamps an overshooting tick to the end and pauses without connecting a controller");
        Click(PreviewStartButton);
        Assert(PreviewSlider.Value == 0, "beginning control resets the preview position");
        Click(PreviewPlayButton);
        Click(PreviewEndButton);
        Assert(PreviewSlider.Value == 1 && !_previewTimer.IsEnabled, "end control finishes and pauses preview playback");
        Click(PreviewPlayButton);
        Assert(PreviewSlider.Value == 0 && _previewTimer.IsEnabled, "play after the end restarts the preview");
        Click(PreviewPlayButton);
        AdvancePreview(estimate);
        Assert(PreviewSlider.Value == 1 && !_previewTimer.IsEnabled && _controller is null,
            "preview completion is clamped and never connects a controller");
        Assert(FindName("RapidsCheck") is null && FindName("PreviewCaption") is null,
            "the removed rapids toggle and origin caption are absent");
        foreach (var view in new[] { "Top", "Front", "Iso" })
        {
            var beforeView = ViewerPixels();
            JobViewer.SetView(view);
            await JobViewer.WaitForRenderAsync();
            Assert(!beforeView.SequenceEqual(ViewerPixels()), view + " changes the actual rendered projection");
        }
        async Task PresentViewer()
        {
            await JobViewer.WaitForRenderAsync();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }
        var cubeRegions = new HashSet<string>();
        foreach (var x in new[] { "LEFT", "RIGHT" })
        foreach (var y in new[] { "FRONT", "BACK" })
        foreach (var z in new[] { "BOTTOM", "TOP" })
        {
            var corner = $"{x}-{y}-{z}";
            JobViewer.SetView(corner);
            await PresentViewer();
            var regions = JobViewer.GetViewCubeTargets().Where(target => target.Kind != "Control").ToArray();
            foreach (var region in regions)
            {
                JobViewer.SetView(corner);
                await PresentViewer();
                Assert(JobViewer.ActivateViewCube(region.Center), region.Name + " responds to its visible cube hit region");
                var expected = new Vector3D();
                foreach (var part in region.Name.Split('-'))
                    expected += part switch
                    {
                        "LEFT" => new Vector3D(-1, 0, 0), "RIGHT" => new Vector3D(1, 0, 0),
                        "FRONT" => new Vector3D(0, -1, 0), "BACK" => new Vector3D(0, 1, 0),
                        "BOTTOM" => new Vector3D(0, 0, -1), _ => new Vector3D(0, 0, 1)
                    };
                expected.Normalize();
                Assert((JobViewer.CameraDirection - expected).Length < 1e-9,
                    region.Name + " snaps to the specified face, edge or corner");
                cubeRegions.Add(region.Kind + ":" + region.Name);
            }
        }
        Assert(cubeRegions.Count(name => name.StartsWith("Face:")) == 6
            && cubeRegions.Count(name => name.StartsWith("Edge:")) == 12
            && cubeRegions.Count(name => name.StartsWith("Corner:")) == 8,
            "all six faces, twelve edges and eight corners can be selected through the cube");
        void HoverCube()
        {
            var face = JobViewer.GetViewCubeTargets().First(target => target.Kind == "Face");
            JobViewer.UpdateViewCubeHover(face.Center);
        }
        string[] CubeControls() => JobViewer.GetViewCubeTargets().Where(target => target.Kind == "Control")
            .Select(target => target.Name).OrderBy(name => name).ToArray();
        string[] headOnControls = { "HOME", "ROTATE-LEFT", "ROTATE-RIGHT", "VIEW-DOWN", "VIEW-LEFT", "VIEW-RIGHT", "VIEW-UP" };
        foreach (var face in new[] { "FRONT", "BACK", "LEFT", "RIGHT", "TOP", "BOTTOM" })
        {
            JobViewer.SetView(face);
            await PresentViewer();
            JobViewer.UpdateViewCubeHover(new Point(-1, -1));
            Assert(CubeControls().Length == 0 && Math.Abs(JobViewer.ViewCubeOpacity - 0.45) < 1e-9,
                face + " hides floating controls and fades the cube while the pointer is away");
            HoverCube();
            Assert(CubeControls().SequenceEqual(headOnControls) && Math.Abs(JobViewer.ViewCubeOpacity - 1) < 1e-9,
                face + " reveals Home, rotation and adjacent-face controls on hover");
            var rotations = JobViewer.GetViewCubeTargets().Where(target => target.Name.StartsWith("ROTATE-"))
                .Select(target => target.Center).ToArray();
            JobViewer.UpdateViewCubeHover(new Point((rotations[0].X + rotations[1].X) / 2,
                (rotations[0].Y + rotations[1].Y) / 2));
            Assert(CubeControls().SequenceEqual(headOnControls),
                face + " keeps controls available while crossing the gap between rotation arrows");
        }
        foreach (var oblique in new[] { "RIGHT-FRONT", "RIGHT-TOP", "RIGHT-FRONT-TOP", "LEFT-BACK-BOTTOM" })
        {
            JobViewer.SetView(oblique);
            await PresentViewer();
            HoverCube();
            Assert(CubeControls().SequenceEqual(new[] { "HOME" }),
                oblique + " exposes only Home and hides face-only rotation controls");
        }
        JobViewer.SetView("FRONT");
        await PresentViewer();
        JobViewer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(JobViewer)!,
            Environment.TickCount, Key.Right) { RoutedEvent = Keyboard.KeyDownEvent });
        await PresentViewer();
        HoverCube();
        Assert(Math.Abs(Vector3D.DotProduct(JobViewer.CameraDirection, new Vector3D(0, -1, 0)) - Math.Cos(Math.PI / 12)) < 1e-9
            && CubeControls().SequenceEqual(new[] { "HOME" }),
            "a fifteen-degree orbit hides rotation and adjacent-face controls while preserving Home");
        async Task CubeControl(string name)
        {
            HoverCube();
            var target = JobViewer.GetViewCubeTargets().Single(target => target.Name == name);
            Assert(JobViewer.ActivateViewCube(target.Center), name + " responds to its cube control");
            await PresentViewer();
        }
        JobViewer.SetView("FRONT");
        await PresentViewer();
        var upBeforeRoll = JobViewer.CameraUp;
        var directionBeforeRoll = JobViewer.CameraDirection;
        await CubeControl("ROTATE-RIGHT");
        Assert((JobViewer.CameraDirection - directionBeforeRoll).Length < 1e-9
            && Math.Abs(Vector3D.DotProduct(upBeforeRoll, JobViewer.CameraUp)) < 1e-9,
            "cube rotation rolls the current view by ninety degrees");
        Assert(CubeControls().SequenceEqual(headOnControls), "a rolled head-on face retains its rotation controls");
        await CubeControl("ROTATE-LEFT");
        Assert((JobViewer.CameraUp - upBeforeRoll).Length < 1e-9, "opposite cube rotation restores orientation");
        await CubeControl("VIEW-RIGHT");
        Assert(Math.Abs(Vector3D.DotProduct(JobViewer.CameraDirection, directionBeforeRoll)) < 1e-9,
            "adjacent face arrow rotates to a perpendicular view");
        await CubeControl("HOME");
        var home = new Vector3D(1, -1, 1); home.Normalize();
        Assert((JobViewer.CameraDirection - home).Length < 1e-9, "cube Home restores the isometric view");
        HoverCube();
        Assert(CubeControls().SequenceEqual(new[] { "HOME" }), "isometric Home hides the face-only rotation controls");
        await CaptureReady("MillBeam-job-view-cube.png");
        await CaptureReady("MillBeam-job-cube-isometric-active.png");
        JobViewer.SetView("FRONT");
        await PresentViewer();
        HoverCube();
        var frontCenter = JobViewer.GetViewCubeTargets().Single(target => target.Name == "FRONT").Center;
        var cubeHome = JobViewer.GetViewCubeTargets().Single(target => target.Name == "HOME").Center;
        JobViewer.UpdateViewCubeHover(cubeHome);
        await JobViewer.WaitForRenderAsync();
        var activeCubePixels = ViewerPixels();
        await CaptureReady("MillBeam-job-cube-front-active.png");
        JobViewer.UpdateViewCubeHover(new Point(-1, -1));
        var idleCubePixels = ViewerPixels();
        // Sample inside the face, clear of its centered label and the floating controls.
        // This verifies the face itself fades, beyond the visible controls disappearing.
        int cubeSample = ((int)Math.Round(frontCenter.Y + 16) * (int)Math.Ceiling(JobViewer.ActualWidth)
            + (int)Math.Round(frontCenter.X + 14)) * 4;
        int fadeDifference = Enumerable.Range(0, 3).Sum(channel => Math.Abs(activeCubePixels[cubeSample + channel]
            - idleCubePixels[cubeSample + channel]));
        Assert(fadeDifference >= 5 && !activeCubePixels.SequenceEqual(idleCubePixels),
            "leaving the cube visibly fades the rendered face and hides the floating controls");
        await CaptureReady("MillBeam-job-cube-front-idle.png");
        Assert(!JobViewer.ActivateViewCube(cubeHome), "hidden Home controls cannot be clicked outside hover");
        JobViewer.SetView("ISO");
        Click(UnitsButton);
        Assert(JobViewer.DisplayInches, "display-unit changes reach the 3D viewer");
        Click(UnitsButton);

        double originalWidth = Width, originalHeight = Height;
        var originalWindowState = WindowState;
        WindowState = WindowState.Normal;
        foreach (var size in new[] { (1366d, 768d), (1093d, 582d), (800d, 500d) })
        {
            Width = size.Item1; Height = size.Item2;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            AssertLayout($"{size.Item1:0}x{size.Item2:0} workspace");
            if (size.Item1 == 1093) await CaptureReady("MillBeam-job-compact.png");
        }
        Width = originalWidth; Height = originalHeight; WindowState = originalWindowState;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        await Import("G21 G90\nG81 X10 Y10 Z-2 R1 F200\nM30", "unsupported-cycle.nc");
        Assert(_program?.Name == "pocket-example.nc" && _jobImportError is not null && JobFileName.Text == _program.Name,
            "an unsupported import preserves the previous file and exposes its error");
        Assert(!StartJobButton.IsEnabled && PreviewSlider.IsEnabled,
            "the previous toolpath remains available for preview after an unsupported import");
        await CaptureReady("MillBeam-job-import-error.png");
        await Import(ExampleProgram(), "pocket-example.nc");
        Assert(PreviewSpeedText.Text == "1x", "loading another file restores the default preview speed");

        PortPicker.SelectedItem = SimulatorPort;
        Assert(Equals(PortPicker.SelectedItem, SimulatorPort), "only the no-machine simulator port is selected");
        Click(ConnectButton);
        await WaitUntil(() => !_uiBusy && _controller?.Snapshot.CanMutate == true,
            "simulator connection and controller readback complete");
        Assert(_activeSimulator is not null && _usingSimulator && ConnectionBadge.Text == "SIMULATOR",
            "the connected device is the simulator");
        Assert(_lastConnectedStateRender.HasValue, "the connected workspace keeps its timed status refresh");
        var connectedBrush = ConnectionBadge.Foreground;
        long connectedRenders = UiStateRenderCount;
        _lastConnectedStateRender = 0;
        RefreshControllerUi(null, EventArgs.Empty);
        Assert(UiStateRenderCount == connectedRenders + 1 && ReferenceEquals(connectedBrush, ConnectionBadge.Foreground),
            "the timed refresh updates connected status and reuses unchanged indicator brushes");
        Assert(WorkZeroCheck.IsEnabled && WorkZeroCheck.IsChecked != true && !StartJobButton.IsEnabled,
            "a connected file still requires work-zero and tool confirmation");
        await WaitUntil(() => _program?.MotionSettings is not null, "an offline file acquires the connected controller's timing limits");
        var geometryBeforeSettingsChange = _program!.Segments;
        await _controller!.SendConsoleAsync("$22=0");
        RenderState();
        Assert(JobMessageText.Text.Contains("Only path size is checked", StringComparison.Ordinal)
            && JobMessageText.Text.Contains("remaining travel", StringComparison.Ordinal),
            "unhomed preflight describes its span-only check before the operator confirms setup");
        await _controller.SendConsoleAsync("$22=1");
        await _controller.SendConsoleAsync("$11=0.025");
        RenderState();
        await WaitUntil(() => _program?.MotionSettings?.JunctionDeviation == .025,
            "changing a controller setting refreshes the loaded preview estimate");
        Assert(!JobMessageText.Text.Contains("Only path size", StringComparison.Ordinal)
            && ReferenceEquals(geometryBeforeSettingsChange, _program!.Segments),
            "re-enabling homing clears the warning and retiming preserves the loaded geometry");
        WorkZeroCheck.IsChecked = true;
        Assert(StartJobButton.IsEnabled, "setup confirmation enables Start Job");
        _activeSimulator!.MotionDuration = TimeSpan.FromMilliseconds(700);
        Click(StartJobButton);
        await WaitUntil(() => _controller!.Job.State == GCodeJobState.Running && _controller.Job.AcknowledgedLines >= 5,
            "Start Job begins accepted file streaming on the simulator");
        Assert(_uiBusy && !JogPad.IsEnabled && !ZJogPad.IsEnabled && !SendButton.IsEnabled
            && !MillingButton.IsEnabled && !LaserButton.IsEnabled && !SetDatumButton.IsEnabled
            && !ClearDatumButton.IsEnabled && !HomeButton.IsEnabled && !WorkButton.IsEnabled,
            "job streaming disables competing jog, console, profile and datum commands");
        Assert(!ImportJobButton.IsEnabled && !DemoJobButton.IsEnabled && !PreviewSlider.IsEnabled
            && !PreviewSlowerButton.IsEnabled && !PreviewFasterButton.IsEnabled && !PreviewStartButton.IsEnabled && !PreviewEndButton.IsEnabled
            && !StartJobButton.IsEnabled && StopJobButton.IsEnabled && StopButton.IsEnabled,
            "job streaming locks import and preview while preserving stop controls");
        Assert(!CloseJobButton.IsEnabled, "a running job's file cannot be closed");
        AssertLayout("running workspace");
        await CaptureReady("MillBeam-job-running.png");
        var runningJobActionBounds = new[] { StartJobButton, PauseJobButton, StopJobButton }
            .Select(button => Bounds(button, Viewport)).ToArray();

        Click(PauseJobButton);
        await WaitUntil(() => _controller!.Job.State == GCodeJobState.Paused && !_jobControlPending,
            "Pause waits for a confirmed hold");
        Assert(_controller!.Snapshot.State == "Hold:0" && Equals(PauseJobButton.Content, "Resume"),
            "confirmed pause changes the action to Resume");
        var acceptedWhilePaused = _controller.Job.AcknowledgedLines;
        var pausedPosition = _controller.Snapshot.WorkPosition;
        await Task.Delay(250);
        Assert(_controller.Job.AcknowledgedLines == acceptedWhilePaused && _controller.Snapshot.WorkPosition == pausedPosition,
            "paused simulator motion and accepted-command progress remain stationary");
        AssertLayout("paused workspace");
        AssertJobActionsStayPut(runningJobActionBounds, "paused workspace");
        await CaptureReady("MillBeam-job-paused.png");
        Click(PauseJobButton);
        await WaitUntil(() => _controller!.Job.State == GCodeJobState.Running && !_jobControlPending
            && _controller.Job.AcknowledgedLines > acceptedWhilePaused, "Resume continues the queued file");
        AssertJobActionsStayPut(runningJobActionBounds, "resumed workspace");
        Click(StopJobButton);
        await WaitUntil(() => !_uiBusy && _controller!.Job.State == GCodeJobState.Stopped && !_controller.Snapshot.Connected,
            "Stop aborts the file, resets the simulator and releases the connection");
        Assert(WorkZeroCheck.IsChecked != true && !PauseJobButton.IsEnabled && !StartJobButton.IsEnabled,
            "a stopped file cannot resume and loses its setup confirmation");
        await CaptureReady("MillBeam-job-stopped.png");

        const string shortProgram = "G21 G90 G17 G94 G54\nT1M6\nM5\nG0 X10 Y10 Z5\nG1 X20 Y15 Z0 F300\nG1 X30 Y10 Z-1\nG0 Z5\nM5\nM30";
        await Import(shortProgram, "completion-check.nc");
        Assert(_program is { HasMotion: true, RequiresInitialToolSetup: true, ToolNumber: 1 }
            && _program.SourceText == shortProgram,
            "a startup T1M6 imports as manual initial tool setup and preserves the original source");
        Assert(Equals(WorkZeroCheck.Content, "Work zero & T1 installed")
            && JobMessageText.Text.Contains("Install tool T1", StringComparison.Ordinal)
            && JobDetails.Text.Contains("Tool: T1 (manual setup)", StringComparison.Ordinal),
            "startup M6 identifies tool T1 in the setup checkbox, message and file details");
        Assert(WorkZeroCheck.IsChecked != true && !StartJobButton.IsEnabled && _controller?.Snapshot.Connected != true,
            "importing startup M6 while offline cannot bypass setup confirmation or start motion");
        AssertLayout("initial manual tool setup workspace");
        await CaptureReady("MillBeam-job-initial-tool-setup.png");
        PortPicker.SelectedItem = SimulatorPort;
        Click(ConnectButton);
        await WaitUntil(() => !_uiBusy && _controller?.Snapshot.CanMutate == true, "a fresh simulator connects after Stop");
        _activeSimulator!.MotionDuration = TimeSpan.FromMilliseconds(160);
        Assert(WorkZeroCheck.IsEnabled && WorkZeroCheck.IsChecked != true && !StartJobButton.IsEnabled
            && JobMessageText.Text.Contains("Install tool T1", StringComparison.Ordinal),
            "connected startup M6 still requires explicit work-zero and installed-tool confirmation");
        WorkZeroCheck.IsChecked = true;
        Assert(StartJobButton.IsEnabled, "confirming tool T1 and work zero enables the manually prepared file");

        await Import(shortProgram.Replace("T1M6\n", "", StringComparison.Ordinal), "no-tool-change.nc");
        Assert(_program is { RequiresInitialToolSetup: false } && Equals(WorkZeroCheck.Content, "Work zero & tool checked")
            && WorkZeroCheck.IsChecked != true && !StartJobButton.IsEnabled
            && !JobDetails.Text.Contains("manual setup", StringComparison.OrdinalIgnoreCase)
            && !JobMessageText.Text.Contains("Install tool T1", StringComparison.Ordinal),
            "replacing an M6 file with a regular file clears its tool-specific message and previous confirmation");
        WorkZeroCheck.IsChecked = true;
        Assert(StartJobButton.IsEnabled, "the replacement file can be confirmed independently");
        await Import(shortProgram, "completion-check.nc");
        WorkZeroCheck.IsChecked = true;
        Assert(StartJobButton.IsEnabled && Equals(WorkZeroCheck.Content, "Work zero & T1 installed"),
            "tool-specific setup can be confirmed again before a subsequent import");
        const string laterToolChange = "G21 G90 G17 G94 G54\nT1M6\nG0 X10 Y10 Z5\nG1 X20 Y15 Z0 F300\nT1M6\nM30";
        await Import(laterToolChange, "unsupported-later-tool-change.nc");
        Assert(_program?.Name == "completion-check.nc" && _jobImportError is not null && _jobImportError.Contains("M6", StringComparison.Ordinal)
            && JobStateText.Text == "Import failed" && JobFileName.Text == "completion-check.nc",
            "an M6 after motion is rejected rather than treated as initial manual setup");
        Assert(Equals(WorkZeroCheck.Content, "Work zero & T1 installed") && WorkZeroCheck.IsChecked != true
            && !StartJobButton.IsEnabled && PreviewSlider.IsEnabled && JobDetails.Text.Contains("Tool: T1", StringComparison.Ordinal),
            "a failed tool-change import keeps the previous preview and requires renewed setup confirmation");

        await Import(shortProgram, "completion-check.nc");
        Assert(_program is { RequiresInitialToolSetup: true } && WorkZeroCheck.IsChecked != true && !StartJobButton.IsEnabled,
            "reloading the valid startup M6 file requires fresh setup confirmation");
        await _controller!.SetWorkDatumAsync();
        RenderState();
        var geometryAtConfirmedOrigin = _program!.Segments;
        WorkZeroCheck.IsChecked = true;
        Click(StartJobButton);
        await WaitUntil(() => !_uiBusy && _controller!.Job.State == GCodeJobState.Completed,
            "the manually prepared startup M6 file reaches confirmed simulator completion");
        Assert(_controller!.JobProgram is { RequiresInitialToolSetup: true, ToolNumber: 1 } completedProgram
            && completedProgram.SourceText == shortProgram && completedProgram.Lines.All(line => !line.Command.Contains("M6", StringComparison.Ordinal)),
            "run preparation preserves the original manual-setup source while streaming only controller-supported commands");
        Assert(_controller!.Snapshot.IsIdle && _controller.Job.AcknowledgedLines == _controller.Job.TotalLines
            && _controller.Job.Progress == 1 && JobProgressBar.Value == 100 && JobStateText.Text == "Complete",
            "completion requires Idle and shows all file commands accepted");
        Assert(_controller.Snapshot.WorkPosition is { } finalPosition
            && Math.Abs(finalPosition.X - 30) < .01 && Math.Abs(finalPosition.Y - 10) < .01 && Math.Abs(finalPosition.Z - 5) < .01,
            "the simulated tool reaches the file's final work coordinates");
        Assert(WorkZeroCheck.IsChecked != true && !StartJobButton.IsEnabled && !PauseJobButton.IsEnabled
            && !StopJobButton.IsEnabled && ImportJobButton.IsEnabled && PreviewSlider.IsEnabled,
            "completion restores import and preview but requires renewed setup confirmation");
        Assert(_controller.JobProgram is { RequiresStartPosition: false } ran && ReferenceEquals(geometryAtConfirmedOrigin, ran.Segments)
            && ran.MotionSettings == _program?.MotionSettings, "Start at a matching confirmed origin reuses the loaded geometry and timing");
        AssertLayout("completed workspace");
        await CaptureReady("MillBeam-job-complete.png");

        ConsoleExpander.IsExpanded = true;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        AssertLayout("expanded console workspace");
        Assert(ConsoleOutput.IsVisible && ConsoleOutput.ActualHeight >= 70 && CommandInput.IsVisible && SendButton.IsVisible,
            "expanding the console retains its output and command input");
        await CaptureReady("MillBeam-job-console.png");
        ConsoleExpander.IsExpanded = false;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        // Close file while connected: only the loaded toolpath goes; the controller is never commanded.
        Assert(CloseJobButton.IsEnabled && _program?.Name == "completion-check.nc" && _controller!.Snapshot.IsIdle,
            "a completed file can be closed while the simulator stays connected and Idle");
        RenderState();
        int closeLogStart = LogMark();
        var positionBeforeClose = _controller.Snapshot.MachinePosition;
        Click(CloseJobButton);
        Assert(_program is null && _runProgram is null && _displayedRunProgram is null, "Close file unloads the toolpath");
        // Status polling continues meanwhile; nothing may be sent to the controller.
        await Task.Delay(600);
        RenderState();
        string closeLog = LogSince(closeLogStart);
        Assert(JobFileName.Text == "No file loaded" && JobFileSummary.Text == ".nc · .gcode · .tap · .ngc"
            && JobStateText.Text == "Import a file to begin" && JobMessageText.Text == "You can preview files without connecting a machine."
            && JobDetails.Text == "Import a file to inspect its toolpath." && JobLineText.Text == "No commands sent"
            && JobProgressBar.Value == 0 && JobProgressText.Text == "0%" && JobElapsedText.Text == "Elapsed  00:00"
            && PreviewTimeText.Text == "Est. —" && PreviewSpeedText.Text == "1x" && Equals(WorkZeroCheck.Content, "Work zero & tool checked"),
            "closing the file restores the exact empty-workspace texts");
        Assert(!StartJobButton.IsEnabled && !PreviewSlider.IsEnabled && !PreviewPlayButton.IsEnabled && !PreviewStartButton.IsEnabled
            && !PreviewEndButton.IsEnabled && PreviewSlider.Value == 0 && WorkZeroCheck.IsChecked != true && !WorkZeroCheck.IsEnabled
            && !CloseJobButton.IsEnabled && ImportJobButton.IsEnabled && DemoJobButton.IsEnabled,
            "a closed file cannot be started or previewed, and another file can be imported");
        Assert(closeLog.Contains("[Job] completion-check.nc closed. No machine command sent.", StringComparison.Ordinal)
            && !closeLog.Contains("> ", StringComparison.Ordinal) && _controller.Snapshot is { Connected: true, IsIdle: true }
            && _controller.Snapshot.MachinePosition == positionBeforeClose,
            "closing the file is logged and sends no controller command; the connected machine does not move");
        AssertLayout("closed file workspace");
        await CaptureReady("MillBeam-job-closed.png");
        Click(DisconnectButton);
        await WaitUntil(() => _controller?.Snapshot.Connected != true && !_uiBusy,
            "job UI smoke test releases the simulator connection");
    }
}
