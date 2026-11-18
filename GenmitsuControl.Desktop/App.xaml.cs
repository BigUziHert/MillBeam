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
            File.WriteAllText(Path.Combine(folder, failure is null ? "gpu-library-results.txt" : "gpu-library-error.txt"),
                failure ?? "PASS Loaded MillBeam.ViewerGpu.dll and resolved all viewer entry points.");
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
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "MillBeam", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        var window = new MainWindow();
        MainWindow = window;
        if (e.Args.Contains("--smoke-test") || e.Args.Contains("--job-ui-test") || e.Args.Contains("--performance-test"))
        {
            bool performanceTest = e.Args.Contains("--performance-test");
            bool jobUiTest = e.Args.Contains("--job-ui-test");
            var index = Array.IndexOf(e.Args, performanceTest ? "--performance-test" : jobUiTest ? "--job-ui-test" : "--smoke-test");
            string folder = index + 1 < e.Args.Length ? e.Args[index + 1] : Path.GetTempPath();
            window.Loaded += async (_, _) =>
            {
                try
                {
                    if (performanceTest) await window.RunPerformanceSmokeTestAsync(folder, e.Args.Skip(index + 2).ToArray());
                    else if (jobUiTest) await window.RunJobUiSmokeTestAsync(folder);
                    else await window.RunSmokeTestAsync(folder);
                    Shutdown(0);
                }
                catch (Exception ex)
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, performanceTest ? "performance-smoke-error.txt" : jobUiTest ? "job-ui-smoke-error.txt" : "ui-smoke-error.txt"), ex.ToString());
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
