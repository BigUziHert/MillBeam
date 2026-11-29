using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace GenmitsuControl.Desktop;

public partial class MainWindow
{
    internal async Task RunGraphicsSettingsTestsAsync(string folder, bool requireHardware, bool expectSoftware)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var results = new List<string>();
        void Check(bool passed, string description)
        {
            if (!passed) throw new InvalidOperationException(description);
            results.Add("PASS " + description);
            File.WriteAllLines(Path.Combine(folder, "graphics-settings-results.txt"), results);
        }

        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Task Settle() => JobViewer.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(25));
        await RunNvidiaRefreshChecksAsync(Check);
        Check(JobViewer.RequestedGraphicsDriver == "D3D9" && JobViewer.ActualRenderBackend == "Pending",
            "A fresh profile uses DirectX 9 and waits for a toolpath before reporting an active renderer.");
        File.WriteAllText(_settingsPath, "invalid JSON");
        Check(GraphicsPreferences.Load(_settingsPath) == "D3D9", "A damaged preference uses the default.");
        File.WriteAllText(_settingsPath, """{"graphicsDriver":"D3D11","graphicsDriver":"OpenGL"}""");
        Check(GraphicsPreferences.Load(_settingsPath) == "D3D9", "Duplicate preference keys recover to the default.");
        File.WriteAllText(_settingsPath, """{"graphicsDriver":"Unknown","otherSetting":42}""");
        Check(GraphicsPreferences.Load(_settingsPath) == "D3D9", "An unrecognized graphics driver uses the default.");

        Click(AppSettingsButton);
        var settings = _settingsWindow ?? throw new InvalidOperationException("Settings did not open.");
        Click(AppSettingsButton);
        Check(ReferenceEquals(settings, _settingsWindow) && IsEnabled && settings.IsVisible,
            "Settings opens once and keeps the main window available.");
        Check(settings.DriverPicker.Items.Count == 5 && Equals(settings.DriverPicker.SelectedValue, "D3D9"),
            "Settings lists all five driver choices and restores the current preference.");
        settings.DriverPicker.SelectedValue = "OpenGL";
        settings.Close();
        Check(JobViewer.RequestedGraphicsDriver == "D3D9", "Closing without Apply preserves the current driver.");
        Click(AppSettingsButton);
        settings = _settingsWindow!;
        settings.DriverPicker.SelectedValue = "D3D11";
        using (var locked = new FileStream(_settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Click(settings.ApplyButton);
            Check(settings.SaveError.IsVisible && settings.ApplyButton.IsEnabled && JobViewer.RequestedGraphicsDriver == "D3D9",
                "A failed save reports the error and leaves the active preference intact.");
        }
        settings.DriverPicker.SelectedValue = "D3D9";

        string fixture = Path.Combine(folder, "graphics-settings.nc");
        File.WriteAllLines(fixture, ["G21 G90 G94", "G0 X8 Y4 Z2", "G1 Z-1 F200", "G1 X48 Y8",
            "G1 X32 Y35 Z-2", "G1 X8 Y4", "G0 Z2", "G0 X58 Y18", "G1 Z-1 F200", "G1 X65 Y31", "M30"]);
        await ImportJobFileAsync(fixture);
        await Settle();
        Check(_program is { HasMotion: true } && _controller is null, "The test toolpath loads in the disconnected workspace.");

        foreach (var driver in new[] { "D3D11", "OpenGL", "D3D12", "D3D9", "Auto" })
        {
            var before = JobViewer.GetPublishedPathCamera();
            settings.DriverPicker.SelectedValue = driver;
            Click(settings.ApplyButton);
            await Settle();
            var actual = JobViewer.ActualRenderBackend;
            var expected = driver == "Auto" ? "D3D11" : driver;
            Check(JobViewer.RequestedGraphicsDriver == driver && GraphicsPreferences.Load(_settingsPath) == driver &&
                !settings.ApplyButton.IsEnabled, driver + " applies and persists.");
            Check(actual == expected || (!requireHardware && (actual is "D3D9" or "Software") &&
                  !string.IsNullOrWhiteSpace(JobViewer.GraphicsFallbackReason)), driver + " renders with " + actual +
                  (actual == expected ? "." : " after fallback. " + JobViewer.GraphicsFallbackReason));
            if (expectSoftware) Check(actual == "Software", driver + " uses software in the CPU-only package.");
            Check(settings.ActiveRenderer.Text == GraphicsPreferences.DisplayName(actual),
                $"{driver} reports the published {actual} backend in Settings (shown: {settings.ActiveRenderer.Text}).");
            Check(before == JobViewer.GetPublishedPathCamera(), driver + " preserves the published camera.");
            var version = JobViewer.PublishedRenderVersion;
            JobViewer.PanInteractive(8, -5);
            await Settle();
            Check(JobViewer.PublishedRenderVersion > version && JobViewer.GetPublishedPathCamera() != before,
                driver + " draws a new camera after panning.");
            if (actual is "D3D11" or "D3D12" or "OpenGL")
                Check(JobViewer.NativeOverlayMatchesDisplayedCamera(), driver + " keeps its retained overlay aligned with the new camera.");
            JobViewer.ColorByZ = true;
            await Settle();
            var colored = JobViewer.ActualRenderBackend;
            Check((colored == expected || (!requireHardware && (colored is "D3D9" or "Software") &&
                !string.IsNullOrWhiteSpace(JobViewer.GraphicsFallbackReason))) &&
                settings.ActiveRenderer.Text == GraphicsPreferences.DisplayName(colored),
                driver + " draws Color by Z with " + colored + ".");
            JobViewer.ColorByZ = false;
            await Settle();
        }

        settings.DriverPicker.SelectedValue = "OpenGL";
        Click(settings.ApplyButton);
        await Settle();
        Click(UnitsButton);
        await Settle();
        Check(JobViewer.DisplayInches && JobViewer.ActualRenderBackend != "Pending",
            "Inch display renders after a backend change.");
        if (JobViewer.ActualRenderBackend == "OpenGL")
            Check(JobViewer.NativeOverlayMatchesDisplayedCamera(), "Switching to inches refreshes the retained annotations.");
        Click(UnitsButton);
        Width = 890;
        Height = 600;
        await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ApplicationIdle);
        await Settle();
        Check(JobViewer.PublishedViewVersion == JobViewer.DesiredViewVersion &&
            (!requireHardware || JobViewer.ActualRenderBackend == "OpenGL"),
            "The compact window renders the latest camera and restores the chosen driver.");
        Check(JsonNode.Parse(File.ReadAllText(_settingsPath))!["otherSetting"]!.GetValue<int>() == 42,
            "Saving a graphics driver preserves other preferences.");
        settings.Close();
        var reopened = new MainWindow(_settingsPath);
        try
        {
            Check(reopened.JobViewer.RequestedGraphicsDriver == "OpenGL", "A new main window restores the saved driver.");
        }
        finally { reopened.Close(); }
    }
}
