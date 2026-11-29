using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace GenmitsuControl.Desktop;

public sealed partial class ToolpathViewer
{
    internal bool ComparisonHeld { get; set; }
    internal bool ComparisonPointerDown => IsMouseCaptured || ComparisonHeld;
    internal ToolpathCamera ComparisonCamera => CurrentCamera();
    private static readonly Func<ToolpathViewer,int>? PrototypeCutCount = typeof(ToolpathViewer)
        .GetProperty("PresentedCutCount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
        ?.GetGetMethod(true)?.CreateDelegate<Func<ToolpathViewer,int>>();
    internal int ComparisonCutCount => PrototypeCutCount?.Invoke(this) ?? _gpuRenderer?.PublishedCutCount ?? 0;
    internal string ComparisonBackend =>
        GetType().GetProperty("ActualRenderBackend", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.Instance)?.GetValue(this) as string ?? (_gpuDisplaying ? "D3D9" : "Software");
}

public partial class MainWindow
{
    internal async Task MeasureRendererAsync(string folder, string path, int seconds)
    {
        if (seconds < 1 || seconds > 600) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (_controller != null) throw new InvalidOperationException("Expected a disconnected MainWindow.");
        await ImportJobFileAsync(path);
        if (_program is null) throw new InvalidOperationException(_jobImportError ?? "No toolpath");
        var v = JobViewer;
        v.ShowRapids = true;
        v.ColorByZ = false;
        string backend = Environment.GetEnvironmentVariable("MILLBEAM_VIEWER_D3D11") == "1" ? "D3D11" : "D3D9";
        await Fit();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var origin = v.PointToScreen(new Point());
        var dpi = VisualTreeHelper.GetDpi(v);
        int x = (int)Math.Round(origin.X), y = (int)Math.Round(origin.Y);
        int width = (int)Math.Round(v.ActualWidth * dpi.DpiScaleX), height = (int)Math.Round(v.ActualHeight * dpi.DpiScaleY);
        if (!v.IsVisible || WindowState != WindowState.Maximized || width < 196 || height < 8)
            throw new InvalidOperationException("Expected a visible, maximized main window and usable viewport.");
        int rapids = _program.Segments.Count(s => s.Rapid);
        Json("stamp.json", new { left = x+4, top = y+4, viewportX=x, viewportY=y, width, height,
            dpiX=dpi.DpiScaleX, dpiY=dpi.DpiScaleY, hwnd=new WindowInteropHelper(this).Handle.ToInt64(),
            qpcHz=Stopwatch.Frequency, process=Environment.ProcessId, backend=v.ComparisonBackend,
            Camera=ArrayFrom(v.ComparisonCamera), settledView=v.PublishedViewVersion, zoom=v.ZoomFactor, segments=_program.Segments.Count,
            boundsMin=new[]{_program.Min.X,_program.Min.Y,_program.Min.Z}, boundsMax=new[]{_program.Max.X,_program.Max.Y,_program.Max.Z},
            presentedCuts=v.ComparisonCutCount,
            cuts=_program.Segments.Count-rapids, rapids, v.ShowRapids, v.ColorByZ });
        await Gate("ready.txt",150);
        using var process = Process.GetCurrentProcess();
        foreach (string gesture in new[] { "orbit","pan","wheel" })
        {
            await Fit();
            var center = new Point(v.ActualWidth / 2,v.ActualHeight / 2);
            var anchor = new Point(v.ActualWidth * .57,v.ActualHeight * .43);
            var previous = center;
            if (gesture == "orbit") v.BeginPointerOrbit(center);
            v.ComparisonHeld = gesture != "wheel";
            int hz = 240, slots = checked(seconds*hz), applied = 0, packets = 0;
            long firstView=v.DesiredViewVersion, firstPublished=v.PublishedRenderVersion;
            var samples = new List<(long before,long qpc,long view,int slot,ToolpathCamera camera,long published,int cutCount)>(slots);
            int minCutCount=int.MaxValue, maxCutCount=0, lastCutCount=0;
            process.Refresh();
            double cpuStart=process.TotalProcessorTime.TotalSeconds;
            long workingSetStart=process.WorkingSet64;
            long previousSkipped = 0;
            using var timer = new ViewerEndurancePacing(hz);
            long start=Stopwatch.GetTimestamp();
            try
            {
                // Replay every nominal input slot, including missed timer slots in the next packet.
                // Both renderers receive the same sequence through the real camera gesture methods.
                while (applied<slots)
                {
                    await timer.WaitNextAsync();
                    // Each delivered timer deadline advances one slot. Its skipped-period
                    // count reports the additional slots that elapsed under backpressure.
                    long skipped = timer.SkippedPeriods;
                    int latest = (int)Math.Min(slots, applied + 1L + (skipped - previousSkipped));
                    previousSkipped = skipped;
                    long now=Stopwatch.GetTimestamp();
                    for(int slot=applied+1;slot<=latest;slot++)
                    {
                        double t=slot/(double)hz;
                        double Triangle(double turns)=>2/Math.PI*Math.Asin(Math.Sin(turns*2*Math.PI));
                        var position=new Point(center.X+.32*v.ActualWidth*Triangle(.29*t),center.Y+.29*v.ActualHeight*Triangle(.21*t));
                        Vector delta=position-previous;
                        if(gesture=="orbit") v.OrbitPointer(delta.X,delta.Y);
                        else if(gesture=="pan") v.PanInteractive(delta.X,delta.Y);
                        else
                        {
                            double target=Math.Pow(3,Triangle(.34*t));
                            int wheel=(int)Math.Round(1200*(v.ZoomFactor/target-1));
                            if(wheel!=0) v.ZoomWheel(wheel,anchor);
                        }
                        previous=position;
                    }
                    applied=latest;
                    long after=Stopwatch.GetTimestamp();
                    lastCutCount=v.ComparisonCutCount;
                    samples.Add((now,after,v.DesiredViewVersion,latest,v.ComparisonCamera,v.PublishedViewVersion,lastCutCount));
                    minCutCount=Math.Min(minCutCount,lastCutCount);
                    maxCutCount=Math.Max(maxCutCount,lastCutCount);
                    packets++;
                }
            }
            finally { v.ComparisonHeld=false; }
            long end=Stopwatch.GetTimestamp();
            if (slots - packets > timer.SkippedPeriods)
                throw new InvalidOperationException("Input batching exceeded the timer's skipped periods.");
            process.Refresh();
            double cpu=process.TotalProcessorTime.TotalSeconds-cpuStart;
            long workingSetEnd=process.WorkingSet64;
            if(gesture=="orbit") v.EndPointerOrbit();
            if(v.ComparisonBackend!=backend || _controller!=null || !v.ShowRapids || v.IsMouseCaptured || v.DesiredViewVersion<=firstView)
                throw new InvalidOperationException("Camera, backend, input capture or controller state changed unexpectedly.");
            Json(gesture+".json",new { start,end,firstView,lastView=v.DesiredViewVersion,slots,packets,timer.SkippedPeriods,
                firstPublished,lastPublished=v.PublishedRenderVersion,cpuSeconds=cpu,workingSetStart,workingSetEnd,
                finalCamera=ArrayFrom(samples[^1].camera),minCutCount,maxCutCount,lastCutCount,backend=v.ComparisonBackend });
            using(var writer=new StreamWriter(Path.Combine(folder,gesture+"-input.csv")))
            {
                writer.WriteLine("qpc,view,slot,commandStartQpc,cx,cy,cz,rx,ry,rz,ux,uy,uz,scale,panX,panY,width,height,publishedView,presentedCuts");
                foreach(var s in samples) writer.WriteLine($"{s.qpc},{s.view},{s.slot},{s.before},"+
                    string.Join(",",ArrayFrom(s.camera).Select(d=>d.ToString("R",CultureInfo.InvariantCulture)))+
                    $",{s.published},{s.cutCount}");
            }
            await v.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(90));
        }
        Json("complete.json",new { backend=v.ComparisonBackend });
        await Gate("observers-stopped.txt",60);

        async Task Fit()
        {
            v.SetView("ISO");
            await v.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds(120));
            if(v.ComparisonBackend!=backend) throw new InvalidOperationException($"Expected {backend}, got {v.ComparisonBackend}.");
        }
        async Task Gate(string name,int timeout)
        {
            var watch=Stopwatch.StartNew();
            while(!File.Exists(Path.Combine(folder,name)))
            {
                if(watch.Elapsed.TotalSeconds>timeout) throw new TimeoutException(name);
                await Task.Delay(20);
            }
        }
        void Json(string name,object value)
        {
            string dest=Path.Combine(folder,name);
            File.WriteAllText(dest+".tmp",JsonSerializer.Serialize(value));File.Move(dest+".tmp",dest,true);
        }
        static double[] ArrayFrom(ToolpathCamera c) => [c.Center.X,c.Center.Y,c.Center.Z,c.Right.X,c.Right.Y,c.Right.Z,
            c.Up.X,c.Up.Y,c.Up.Z,c.Scale,c.PanX,c.PanY,c.Width,c.Height];
    }
}
