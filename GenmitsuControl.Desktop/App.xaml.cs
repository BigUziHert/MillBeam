using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace GenmitsuControl.Desktop;

public partial class App : Application
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    protected override void OnStartup(StartupEventArgs e)
    {
        // Give the renamed application its own stable taskbar identity.
        SetCurrentProcessExplicitAppUserModelID("MillBeam.Control");
        base.OnStartup(e);
        int gpuLibraryTest = Array.IndexOf(e.Args, "--gpu-library-test");
        if (gpuLibraryTest >= 0)
        {
            string folder = e.Args.ElementAtOrDefault(gpuLibraryTest + 1) ?? Path.GetTempPath();
            Directory.CreateDirectory(folder);
            string? failure = ToolpathGpuRenderer.LibraryFailure;
            if (failure is null)
            {
                try
                {
                    foreach (string driver in new[] { "D3D11", "OpenGL", "D3D12" })
                    {
                        using var library = new NativeViewerApi(driver);
                        if (library.SetCubeAtlas is null || library.SetCube is null)
                            throw new EntryPointNotFoundException($"{driver} is missing the view cube entry points.");
                    }
                }
                catch (Exception ex) { failure = ex.ToString(); }
            }
            File.WriteAllText(Path.Combine(folder, failure is null ? "gpu-library-results.txt" : "gpu-library-error.txt"),
                failure ?? "PASS Loaded all four graphics libraries and resolved their viewer entry points.");
            Shutdown(failure is null ? 0 : 1);
            return;
        }
        var shutdownTestIndex = Array.IndexOf(e.Args, "--shutdown-test");
        var updateUiTestIndex = Array.IndexOf(e.Args, "--update-ui-test");
        var enduranceTestIndex = Array.IndexOf(e.Args, "--endurance-test");
        var fastDragTestIndex = Array.IndexOf(e.Args, "--fast-drag-test");
        if (shutdownTestIndex >= 0 || updateUiTestIndex >= 0 || enduranceTestIndex >= 0 || fastDragTestIndex >= 0)
        {
            int testIndex = fastDragTestIndex >= 0 ? fastDragTestIndex : enduranceTestIndex >= 0 ? enduranceTestIndex : shutdownTestIndex >= 0 ? shutdownTestIndex : updateUiTestIndex;
            string folder = testIndex + 1 < e.Args.Length ? e.Args[testIndex + 1] : Path.GetTempPath();
            string errorName = fastDragTestIndex >= 0 ? "fast-drag-error.txt" : enduranceTestIndex >= 0 ? "endurance-error.txt" : shutdownTestIndex >= 0 ? "shutdown-smoke-error.txt" : "update-ui-smoke-error.txt";
            Directory.CreateDirectory(folder);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            DispatcherUnhandledException += (_, args) =>
            {
                File.AppendAllText(Path.Combine(folder, errorName), args.Exception + Environment.NewLine);
                args.Handled = true;
                Shutdown(1);
            };
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    if (fastDragTestIndex >= 0) await ViewerFastDragSmokeTests.RunAsync(folder, e.Args.Skip(testIndex + 2).ToArray());
                    else if (enduranceTestIndex >= 0) await EnduranceSmokeTests.RunAsync(folder, e.Args.Skip(testIndex + 2).ToArray());
                    else if (shutdownTestIndex >= 0) await GenmitsuControl.Desktop.MainWindow.RunShutdownTestsAsync(folder);
                    else await UpdateWindow.RunUpdateUiTestsAsync(folder);
                    Shutdown(0);
                }
                catch (Exception ex)
                {
                    File.AppendAllText(Path.Combine(folder, errorName), ex + Environment.NewLine);
                    Shutdown(1);
                }
            }));
            return;
        }
        string? mainTest = e.Args.FirstOrDefault(arg => arg is "--smoke-test" or "--job-ui-test"
            or "--performance-test" or "--graphics-settings-test");
        int testArgument = mainTest is null ? -1 : Array.IndexOf(e.Args, mainTest);
        string testFolder = e.Args.ElementAtOrDefault(testArgument + 1) ?? Path.GetTempPath();
        string errorFile = mainTest switch
        {
            "--graphics-settings-test" => "graphics-settings-error.txt",
            "--performance-test" => "performance-smoke-error.txt",
            "--job-ui-test" => "job-ui-smoke-error.txt",
            _ => "ui-smoke-error.txt"
        };
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            if (mainTest is null)
                MessageBox.Show(args.Exception.Message, "MillBeam", MessageBoxButton.OK, MessageBoxImage.Error);
            else
            {
                Directory.CreateDirectory(testFolder);
                File.AppendAllText(Path.Combine(testFolder, errorFile), args.Exception + Environment.NewLine);
                Shutdown(1);
            }
        };
        var window = mainTest is null ? new MainWindow() :
            new MainWindow(Path.Combine(testFolder, "preferences-" + Guid.NewGuid().ToString("N"), "settings.json"));
        MainWindow = window;
        if (mainTest is not null)
        {
            window.Loaded += async (_, _) =>
            {
                try
                {
                    if (mainTest == "--graphics-settings-test")
                        await window.RunGraphicsSettingsTestsAsync(testFolder, e.Args.Contains("--require-graphics-hardware"), e.Args.Contains("--expect-software"));
                    else if (mainTest == "--performance-test")
                        await window.RunPerformanceSmokeTestAsync(testFolder, e.Args.Skip(testArgument + 2).ToArray());
                    else if (mainTest == "--job-ui-test") await window.RunJobUiSmokeTestAsync(testFolder);
                    else await window.RunSmokeTestAsync(testFolder);
                    Shutdown(0);
                }
                catch (Exception ex)
                {
                    Directory.CreateDirectory(testFolder);
                    File.WriteAllText(Path.Combine(testFolder, errorFile), ex.ToString());
                    Shutdown(1);
                }
            };
        }
        else if (Environment.ProcessPath is { } executable)
        {
            window.Loaded += async (_, _) =>
            {
                var messages = await Task.Run(() => GenmitsuControl.Updates.UpdateStaging.CollectStartupMessages(executable));
                if (messages.Count > 0 && window.IsVisible)
                    MessageBox.Show(window, string.Join(Environment.NewLine + Environment.NewLine, messages), "MillBeam update", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
        }
        // Register Loaded handlers before showing the window, as layout can run synchronously.
        window.Show();
    }
}
