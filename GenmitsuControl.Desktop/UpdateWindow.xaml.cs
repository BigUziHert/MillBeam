using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using GenmitsuControl.Updates;

namespace GenmitsuControl.Desktop;

internal sealed class UpdateDownloadSession
{
    internal PreparedUpdate? Download { get; private set; }
    internal string? InstalledVersion { get; private set; }
    internal bool IncludeDevelopment { get; private set; }

    internal void Store(PreparedUpdate download, string installedVersion, bool includeDevelopment)
    {
        Clear();
        Download = download;
        InstalledVersion = installedVersion;
        IncludeDevelopment = includeDevelopment;
    }

    internal void Clear()
    {
        Download?.Dispose();
        Download = null;
    }
}

public partial class UpdateWindow : Window
{
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly GitHubUpdateClient _client;
    private readonly string _version;
    private readonly Func<PreparedUpdate, string, CancellationToken, Task<UpdateHandoff>> _prepareUpdate;
    private UpdateRelease? _release;
    private readonly UpdateDownloadSession _downloads;
    private PreparedUpdate? _downloaded => _downloads.Download;
    private bool _preparing;
    private bool _working;
    private bool _initialized;
    public UpdateHandoff? Handoff { get; private set; }

    public UpdateWindow() : this(null) { }

    internal UpdateWindow(UpdateDownloadSession? downloads) : this(GitHubUpdateClient.CreateHttpClient(),
        (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.5.0-dev.0.0").Split('+')[0],
        UpdateInstaller.PrepareAsync, downloads) { }

    // Tests use an in-memory HTTP handler and a preparation delegate that cannot
    // start an installer, so exercising the real dialog never reaches a network
    // or replaces a file.
    internal UpdateWindow(HttpClient http, string version,
        Func<PreparedUpdate, string, CancellationToken, Task<UpdateHandoff>> prepareUpdate, UpdateDownloadSession? downloads = null)
    {
        _http = http;
        _version = version;
        _prepareUpdate = prepareUpdate;
        _downloads = downloads ?? new UpdateDownloadSession();
        if (_downloads.Download is { } saved && (_downloads.InstalledVersion != version || !System.IO.File.Exists(saved.FilePath)))
            _downloads.Clear();
        InitializeComponent();
        _client = new GitHubUpdateClient(_http);
        InstalledVersion.Text = "Installed: " + _version;
        DevelopmentCheck.IsChecked = _downloaded is null ? _version.Contains("-dev.", StringComparison.OrdinalIgnoreCase) : _downloads.IncludeDevelopment;
        _initialized = true;
        Loaded += async (_, _) =>
        {
            if (_downloaded is { } pending) ShowReady(pending);
            else await CheckAsync();
        };
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            if (downloads is null || _preparing) _downloads.Clear();
            _http.Dispose();
        };
    }

    private void ShowReady(PreparedUpdate download)
    {
        _release = download.Release;
        UpdateStatus.Text = "MillBeam " + _release.Version + " is ready to install.";
        UpdateDetail.Text = "Restart now, or return here before you exit MillBeam to install the download.";
        UpdateAction.Content = "Restart and install";
    }

    private void SetWorking(bool working)
    {
        _working = working;
        UpdateProgress.IsIndeterminate = true;
        UpdateAction.IsEnabled = DevelopmentCheck.IsEnabled = !working;
        UpdateProgress.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task CheckAsync()
    {
        if (_working || _lifetime.IsCancellationRequested) return;
        SetWorking(true);
        _release = null;
        UpdateStatus.Text = "Checking GitHub…";
        UpdateDetail.Text = "";
        try
        {
            _release = await _client.CheckAsync(_version, DevelopmentCheck.IsChecked == true, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            UpdateStatus.Text = _release is null ? "No newer release is available." : "MillBeam " + _release.Version + " is available.";
            UpdateDetail.Text = _release is null ? "You're up to date for the selected release channel." : "Download this GitHub release, then restart when you’re ready.";
            UpdateAction.Content = _release is null ? "Check again" : "Download update";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowFailure("Could not check for updates.", ex); }
        finally { if (!_lifetime.IsCancellationRequested) SetWorking(false); }
    }

    private void ShowFailure(string heading, Exception ex)
    {
        _release = null;
        UpdateStatus.Text = heading;
        UpdateDetail.Text = ex.Message;
        UpdateAction.Content = "Check again";
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (_working) return;
        if (_release is null) { await CheckAsync(); return; }
        SetWorking(true);
        try
        {
            if (_downloaded is null)
            {
                UpdateStatus.Text = "Downloading MillBeam " + _release.Version + "…";
                UpdateDetail.Text = "Verifying the size and SHA-256 of the GitHub release.";
                UpdateProgress.Value = 0;
                UpdateProgress.IsIndeterminate = false;
                var progress = new Progress<int>(percent =>
                {
                    if (_working && !_lifetime.IsCancellationRequested && !UpdateProgress.IsIndeterminate)
                        UpdateProgress.Value = percent;
                });
                var download = await _client.DownloadAsync(_release, progress, _lifetime.Token);
                if (_lifetime.IsCancellationRequested) { download.Dispose(); return; }
                _downloads.Store(download, _version, DevelopmentCheck.IsChecked == true);
                ShowReady(download);
                return;
            }
            _preparing = true;
            UpdateStatus.Text = "Preparing to restart…";
            var target = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find this MillBeam executable. Download the portable app from GitHub releases.");
            Handoff = await _prepareUpdate(_downloaded, target, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) { Handoff.Cancel(); Handoff = null; return; }
            DialogResult = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { Handoff?.Cancel(); }
        catch (Exception ex)
        {
            Handoff?.Cancel(); Handoff = null;
            if (_lifetime.IsCancellationRequested) return;
            _downloads.Clear();
            ShowFailure("The update was not installed.", ex);
        }
        finally { _preparing = false; if (!_lifetime.IsCancellationRequested) SetWorking(false); }
    }

    private void Channel_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _working) return;
        _downloads.Clear();
        _release = null;
        UpdateStatus.Text = "Ready to check the selected channel.";
        UpdateDetail.Text = "";
        UpdateAction.Content = "Check again";
    }

    private void Releases_Click(object sender, RoutedEventArgs e) => OpenReleasePage("https://github.com/BigUziHert/MillBeam/releases");

    private void OpenReleasePage(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { UpdateDetail.Text = "Could not open GitHub: " + ex.Message; }
    }
}
