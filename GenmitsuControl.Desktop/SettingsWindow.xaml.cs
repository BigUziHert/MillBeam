using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace GenmitsuControl.Desktop;

public partial class SettingsWindow : Window
{
    private readonly ToolpathViewer _viewer;
    private readonly string _settingsPath;
    private readonly Func<NvidiaRefreshMode> _readRefresh;
    private readonly Func<bool, NvidiaRefreshMode> _setRefresh;
    private NvidiaRefreshMode _refreshMode;

    internal SettingsWindow(ToolpathViewer viewer, string settingsPath, Func<NvidiaRefreshMode>? readRefresh = null,
        Func<bool, NvidiaRefreshMode>? setRefresh = null)
    {
        _viewer = viewer;
        _settingsPath = settingsPath;
        _readRefresh = readRefresh ?? NvidiaRefreshProfile.Read;
        _setRefresh = setRefresh ?? NvidiaRefreshProfile.SetFixed;
        InitializeComponent();
        DriverPicker.ItemsSource = GraphicsPreferences.Choices;
        DriverPicker.SelectedValue = viewer.RequestedGraphicsDriver;
        viewer.GraphicsBackendChanged += BackendChanged;
        RefreshActiveRenderer();
        Loaded += async (_, _) => ShowRefreshMode(await Task.Run(_readRefresh));
    }

    private void BackendChanged(object? sender, EventArgs e) => RefreshActiveRenderer();

    private void RefreshActiveRenderer()
    {
        var actual = _viewer.ActualRenderBackend;
        ActiveRenderer.Text = actual == "Pending" ? "Waiting for a toolpath frame" : GraphicsPreferences.DisplayName(actual);
        FallbackDetail.Text = _viewer.GraphicsFallbackReason;
        FallbackDetail.Visibility = string.IsNullOrWhiteSpace(FallbackDetail.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Driver_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DriverPicker.SelectedValue is not string driver) return;
        AutoHint.Visibility = driver == "Auto" ? Visibility.Visible : Visibility.Collapsed;
        SaveError.Visibility = Visibility.Collapsed;
        ApplyButton.IsEnabled = driver != _viewer.RequestedGraphicsDriver;
    }

    private void ShowRefreshMode(NvidiaRefreshMode mode)
    {
        if (!IsLoaded) return;
        _refreshMode = mode;
        NvidiaRefreshPanel.Visibility = mode == NvidiaRefreshMode.Unavailable ? Visibility.Collapsed : Visibility.Visible;
        NvidiaRefreshButton.Visibility = mode is NvidiaRefreshMode.DriverDefault or NvidiaRefreshMode.Fixed
            ? Visibility.Visible : Visibility.Collapsed;
        NvidiaRefreshButton.Content = mode == NvidiaRefreshMode.Fixed ? "Restore driver default" : "Use fixed refresh for MillBeam";
        NvidiaRefreshButton.IsEnabled = true;
        NvidiaRefreshDetail.Text = mode switch
        {
            NvidiaRefreshMode.DriverDefault => "Use a fixed monitor refresh rate while MillBeam is active if windowed G-SYNC slows the pointer. Restart MillBeam after changing this setting.",
            NvidiaRefreshMode.Fixed => "MillBeam has a fixed-refresh override. Restore the NVIDIA driver default to follow your usual refresh settings. Changes take effect when MillBeam restarts.",
            NvidiaRefreshMode.InheritedFixed => "Your NVIDIA driver already uses fixed refresh for MillBeam.",
            NvidiaRefreshMode.External => "An existing NVIDIA profile controls refresh for MillBeam. You can review it in NVIDIA Control Panel.",
            _ => ""
        };
    }

    private async void NvidiaRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshMode is not (NvidiaRefreshMode.DriverDefault or NvidiaRefreshMode.Fixed) || !NvidiaRefreshButton.IsEnabled) return;
        bool enable = _refreshMode == NvidiaRefreshMode.DriverDefault;
        NvidiaRefreshButton.IsEnabled = false;
        try
        {
            ShowRefreshMode(await Task.Run(() => _setRefresh(enable)));
            if (IsLoaded)
            {
                SaveError.Visibility = Visibility.Collapsed;
                NvidiaRefreshDetail.Text = (enable ? "Fixed refresh saved." : "Driver default restored.") +
                    " Restart MillBeam for the change to take effect.";
            }
        }
        catch (Exception error) when (error is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            ShowRefreshMode(await Task.Run(_readRefresh));
            if (!IsLoaded) return;
            SaveError.Text = "Could not change the NVIDIA refresh setting. " + error.Message;
            SaveError.Visibility = Visibility.Visible;
        }
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (DriverPicker.SelectedValue is not string driver || driver == _viewer.RequestedGraphicsDriver) return;
        try { GraphicsPreferences.Save(_settingsPath, driver); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveError.Text = "Could not save the graphics setting. " + ex.Message;
            SaveError.Visibility = Visibility.Visible;
            return;
        }
        _viewer.RequestedGraphicsDriver = driver;
        SaveError.Visibility = Visibility.Collapsed;
        ApplyButton.IsEnabled = false;
        RefreshActiveRenderer();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && !e.Handled) { e.Handled = true; Close(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewer.GraphicsBackendChanged -= BackendChanged;
        base.OnClosed(e);
    }
}
