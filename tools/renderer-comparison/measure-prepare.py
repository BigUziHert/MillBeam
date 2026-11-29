"""Build a disposable diagnostic copy. The production application gets no frame stamp or CLI."""
import argparse
import io
import os
from pathlib import Path
import shutil
import subprocess
import zipfile

here=Path(__file__).resolve().parent
repo=here.parent.parent
baseline_commit='6a3e1b6cd7d1c45cd911bd54bd65351c22e1e4d7'
p=argparse.ArgumentParser(description=__doc__)
p.add_argument('output',type=Path)
p.add_argument('--with-d3d11',action='store_true',help='Apply the isolated prototype and build both backends into one diagnostic executable.')
args=p.parse_args()
out=args.output.resolve()
copied_projects = ['GenmitsuControl.Core','GenmitsuControl.Desktop','GenmitsuControl.Updates','scripts']
if any(out.is_relative_to(source) for source in [here, *(repo/name for name in copied_projects)]):
    p.error('Choose an output directory outside the project and renderer-comparison source directories.')
out.mkdir(parents=True,exist_ok=False)
desktop=out/'GenmitsuControl.Desktop'
def replace(file,old,new):
    target=desktop/file
    text=target.read_text(encoding='utf-8-sig')
    if text.count(old)!=1: raise ValueError(f'Expected one diagnostic insertion point in {file}: {old}')
    target.write_text(text.replace(old,new),encoding='utf-8')
# Start from the exact production revision in the fixed-input benchmark manifest.
# The current application has subsequently gained its own native drivers and selector.
archive=subprocess.run(['git','-C',str(repo),'archive','--format=zip',baseline_commit,*copied_projects],
                       stdout=subprocess.PIPE,check=True)
with zipfile.ZipFile(io.BytesIO(archive.stdout)) as source:
    source.extractall(out)
# The optional native prototype and its build files live alongside this harness.
shutil.copytree(here,out/'tools/renderer-comparison',ignore=shutil.ignore_patterns('obj','bin','out','__pycache__'))
if args.with_d3d11:
    project=desktop/'GenmitsuControl.Desktop.csproj'
    if 'BuildViewerD3D11' not in project.read_text(encoding='utf-8-sig'):
        patch=(here/'d3d11-viewer.patch').resolve(strict=True)
        # Keep patch discovery and application inside the disposable copy, even
        # if the user places it beneath the main repository.
        env={**os.environ,'GIT_CEILING_DIRECTORIES':str(out.parent)}
        subprocess.run(['git','apply','--check',str(patch)],cwd=out,env=env,check=True)
        subprocess.run(['git','apply',str(patch)],cwd=out,env=env,check=True)
        managed=(here/'managed').resolve(strict=True)
        for source in managed.rglob('*'):
            if source.is_file():
                dest=desktop/source.relative_to(managed)
                dest.parent.mkdir(exist_ok=True,parents=True)
                shutil.copyfile(source,dest)
shutil.copyfile(here/'measure-probe.cs',desktop/'MainWindow.RendererComparison.cs')
replace('App.xaml.cs','        int gpuLibraryTest', '''        if (e.Args.Length == 4 && e.Args[0] == "--compare-renderers")
        {
            var probeWindow = new MainWindow();
            MainWindow = probeWindow;
            string folder = e.Args[1];
            probeWindow.Loaded += async (_, _) =>
            {
                try
                {
                    probeWindow.WindowState = WindowState.Maximized;
                    await probeWindow.MeasureRendererAsync(folder, e.Args[2], int.Parse(e.Args[3]));
                    Shutdown(0);
                }
                catch (Exception ex) { File.WriteAllText(Path.Combine(folder,"error.txt"),ex.ToString()); Shutdown(1); }
            };
            probeWindow.Show();
            return;
        }
        int gpuLibraryTest''')
for a,b in [('if (IsMouseCaptured) return;','if (ComparisonPointerDown) return;'),('if (_interactiveRender && !IsMouseCaptured)','if (_interactiveRender && !ComparisonPointerDown)'),('IsMouseCaptured ? 160 : 350','ComparisonPointerDown ? 160 : 350')]:
    replace('ToolpathViewer.cs',a,b)
replace('ToolpathViewer.Gpu.cs','(IsMouseCaptured || _wheelZoomInteractive)','(ComparisonPointerDown || _wheelZoomInteractive)')
for token,marker in [('if (!ToolpathGpuRenderer.RenderPair','_gpuRenderer.SetComparisonStamp(DesiredViewVersion, RequestedRenderVersion + 1);'),('if (!_gpuRenderer.Render(camera','_gpuRenderer.SetComparisonStamp(rapidWork?.ViewVersion ?? DesiredViewVersion, rapidWork?.Version ?? RequestedRenderVersion + 1);')]:
    replace('ToolpathViewer.Gpu.cs',token,marker+'\n                '+token)
replace('ToolpathGpuRenderer.cs','    private const string Library','''    internal void SetComparisonStamp(long view,long render) => MillBeamGpu_SetComparisonStamp(_handle,(uint)view,(uint)render);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern void MillBeamGpu_SetComparisonStamp(GpuHandle renderer,uint view,uint render);

    private const string Library''')
native='Native/ToolpathGpu.cpp'
replace(native,'std::mutex gate;','std::mutex gate;\n        std::uint32_t comparisonView=0,comparisonRender=0;')
mark='    if (timing)\n    {\n        timing->end->Issue'
replace(native,mark,'''    if (SUCCEEDED(result) && SUCCEEDED(ended) && renderer.comparisonRender && renderer.width >= 196 && renderer.height >= 8)
    {
        D3DRECT dark[96],light[96]; DWORD dc=0,lc=0;
        for(int i=0;i<96;i++)
        {
            const auto word=i<16?0xcafeu:i<48?renderer.comparisonView:i<80?renderer.comparisonRender:
                (renderer.comparisonView ^ renderer.comparisonRender ^ 0xa55au);
            const int shift=i<16?i:i<48?i-16:i<80?i-48:i-80;
            D3DRECT r={4+2*i,4,6+2*i,8};
            if (word & (1u<<shift)) light[lc++]=r; else dark[dc++]=r;
        }
        if(dc) renderer.device->Clear(dc,dark,D3DCLEAR_TARGET,0xff000000,1,0);
        if(lc) renderer.device->Clear(lc,light,D3DCLEAR_TARGET,0xffffffff,1,0);
    }
'''+mark)
with (desktop/native).open('a',encoding='utf-8') as f:
    f.write('''
extern "C" __declspec(dllexport) void __cdecl MillBeamGpu_SetComparisonStamp(void* context,std::uint32_t view,std::uint32_t render) noexcept
{
    auto* r=static_cast<Renderer*>(context);
    if (!r) return;
    std::lock_guard<std::mutex> lock(r->gate);
    r->comparisonView=view; r->comparisonRender=render;
}
''')
subprocess.run(['dotnet','build',str(desktop/'GenmitsuControl.Desktop.csproj'),'-c','Release','-p:RequireViewerGpu=true',
                '-p:BuildViewerD3D11='+str(args.with_d3d11).lower(),'-p:NuGetAudit=false','--verbosity','quiet'],check=True)
print(desktop/'bin/Release/net8.0-windows/MillBeam.exe')
