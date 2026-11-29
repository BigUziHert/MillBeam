// Diagnostic only. Reads a small version stamp from the composed desktop; never saves screenshots.
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <cstdio>
#include <cstdlib>
#include <cstdint>
#include <fstream>
#include <vector>
#include <stdexcept>
using Microsoft::WRL::ComPtr;

static int64_t Qpc() { LARGE_INTEGER q; QueryPerformanceCounter(&q); return q.QuadPart; }
static void Check(HRESULT hr,const char* operation) { if(FAILED(hr)) { char message[160]; sprintf_s(message,"%s failed: 0x%08X",operation,(unsigned)hr); throw std::runtime_error(message); } }
struct Sample { int64_t present,acquired,read; uint32_t accumulated,view,render; bool valid; };
struct KeepDisplayAwake {
    EXECUTION_STATE previous;
    KeepDisplayAwake():previous(SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED)){}
    ~KeepDisplayAwake(){SetThreadExecutionState(ES_CONTINUOUS);}
};
int wmain(int argc,wchar_t** argv) {
    if(argc!=8 && argc!=9) { fprintf(stderr,"Usage: CaptureStamp left top cellWidth height seconds output.csv output-metadata.txt [stop-file]\n"); return 2; }
    try {
        KeepDisplayAwake awake;
        SetProcessDPIAware();
        int left=_wtoi(argv[1]),top=_wtoi(argv[2]),cellWidth=_wtoi(argv[3]),height=_wtoi(argv[4]);
        double seconds=_wtof(argv[5]);
        if(cellWidth<2 || cellWidth>16 || height<2 || height>64 || seconds<=0 || seconds>3600) throw std::runtime_error("Invalid crop or duration");
        const UINT width=96*cellWidth;
        ComPtr<IDXGIFactory1> factory; Check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)),"CreateDXGIFactory1");
        ComPtr<IDXGIAdapter1> chosen;ComPtr<IDXGIOutput> output;DXGI_OUTPUT_DESC outputDesc{};
        for(UINT ai=0;!output;ai++) {
            ComPtr<IDXGIAdapter1> adapter; if(factory->EnumAdapters1(ai,&adapter)==DXGI_ERROR_NOT_FOUND) break;
            for(UINT oi=0;;oi++) {
                ComPtr<IDXGIOutput> candidate; if(adapter->EnumOutputs(oi,&candidate)==DXGI_ERROR_NOT_FOUND) break;
                DXGI_OUTPUT_DESC desc{};Check(candidate->GetDesc(&desc),"GetDesc");
                if(desc.AttachedToDesktop && left>=desc.DesktopCoordinates.left && top>=desc.DesktopCoordinates.top && left+(int)width<=desc.DesktopCoordinates.right && top+height<=desc.DesktopCoordinates.bottom) {chosen=adapter;output=candidate;outputDesc=desc;break;}
            }
        }
        if(!output) throw std::runtime_error("Stamp rectangle is not wholly on one desktop output");
        if(outputDesc.Rotation!=DXGI_MODE_ROTATION_IDENTITY) throw std::runtime_error("Diagnostic crop currently requires an unrotated desktop output");
        ComPtr<ID3D11Device> device;ComPtr<ID3D11DeviceContext> context;D3D_FEATURE_LEVEL level;
        Check(D3D11CreateDevice(chosen.Get(),D3D_DRIVER_TYPE_UNKNOWN,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,nullptr,0,D3D11_SDK_VERSION,&device,&level,&context),"D3D11CreateDevice");
        ComPtr<IDXGIOutput1> output1;Check(output.As(&output1),"Output1");
        ComPtr<IDXGIOutputDuplication> duplication;Check(output1->DuplicateOutput(device.Get(),&duplication),"DuplicateOutput");
        DXGI_ADAPTER_DESC1 adapterDesc{};Check(chosen->GetDesc1(&adapterDesc),"Adapter description");
        D3D11_TEXTURE2D_DESC stageDesc{};stageDesc.Width=width;stageDesc.Height=height;stageDesc.MipLevels=1;stageDesc.ArraySize=1;stageDesc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;stageDesc.SampleDesc.Count=1;stageDesc.Usage=D3D11_USAGE_STAGING;stageDesc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> staging;Check(device->CreateTexture2D(&stageDesc,nullptr,&staging),"CreateTexture2D");
        D3D11_BOX crop{};crop.left=left-outputDesc.DesktopCoordinates.left;crop.top=top-outputDesc.DesktopCoordinates.top;crop.right=crop.left+width;crop.bottom=crop.top+height;crop.back=1;
        LARGE_INTEGER frequency;QueryPerformanceFrequency(&frequency);const auto start=Qpc();
        std::vector<Sample> samples;samples.reserve((size_t)(seconds*300));
        uint64_t timeouts=0,missed=0;
        std::vector<int64_t> accessLosses;
        std::string captureError;
        try { while((Qpc()-start)/(double)frequency.QuadPart<seconds) {
            if(argc==9 && GetFileAttributesW(argv[8])!=INVALID_FILE_ATTRIBUTES)break;
            DXGI_OUTDUPL_FRAME_INFO info{};ComPtr<IDXGIResource> resource;
            HRESULT hr=duplication->AcquireNextFrame(50,&info,&resource);
            if(hr==DXGI_ERROR_WAIT_TIMEOUT) {timeouts++;continue;}
            if(hr==DXGI_ERROR_ACCESS_LOST) {
                accessLosses.push_back(Qpc());
                duplication.Reset();
                for(int attempt=0;attempt<20;attempt++) {
                    hr=output1->DuplicateOutput(device.Get(),&duplication);
                    if(SUCCEEDED(hr))break;
                    Sleep(50);
                }
                Check(hr,"Recreate lost desktop duplication");
                DXGI_OUTPUT_DESC refreshed{};Check(output->GetDesc(&refreshed),"Refresh desktop output");
                if(refreshed.Rotation!=outputDesc.Rotation || memcmp(&refreshed.DesktopCoordinates,&outputDesc.DesktopCoordinates,sizeof(RECT))!=0)
                    throw std::runtime_error("Desktop geometry changed; capture crop no longer reliable");
                continue;
            }
            Check(hr,"AcquireNextFrame");const auto acquired=Qpc();
            // Pointer-only updates carry no new desktop image or toolpath observation.
            if(info.LastPresentTime.QuadPart==0) {duplication->ReleaseFrame();continue;}
            ComPtr<ID3D11Texture2D> frame;Check(resource.As(&frame),"Desktop texture");
            context->CopySubresourceRegion(staging.Get(),0,0,0,0,frame.Get(),0,&crop);
            D3D11_MAPPED_SUBRESOURCE map{};Check(context->Map(staging.Get(),0,D3D11_MAP_READ,0,&map),"Map stamp");
            const auto* row=(const uint8_t*)map.pData+(height/2)*map.RowPitch;
            auto bits=[&](int first,int count)->uint32_t {uint32_t n=0;for(int i=0;i<count;i++){const auto* p=row+((first+i)*cellWidth+cellWidth/2)*4;unsigned mean=(unsigned(p[0])+p[1]+p[2])/3;if(mean>128)n|=uint32_t(1)<<i;}return n;};
            const auto sync=bits(0,16),view=bits(16,32),render=bits(48,32),check=bits(80,16);
            bool valid=sync==0xCAFE && check==((view^render^0xA55A)&0xFFFF);
            context->Unmap(staging.Get(),0);const auto read=Qpc();
            Check(duplication->ReleaseFrame(),"ReleaseFrame");
            samples.push_back({info.LastPresentTime.QuadPart,acquired,read,info.AccumulatedFrames,view,render,valid});
            if(info.AccumulatedFrames>1)missed+=info.AccumulatedFrames-1;
        }} catch(const std::exception& error) {captureError=error.what();}
        std::ofstream csv(argv[6]);csv<<"presentQpc,acquiredQpc,readQpc,accumulatedFrames,view,render,valid\n";
        size_t validCount=0;for(const auto& s:samples){csv<<s.present<<','<<s.acquired<<','<<s.read<<','<<s.accumulated<<','<<s.view<<','<<s.render<<','<<s.valid<<'\n';if(s.valid)validCount++;}
        std::ofstream meta(argv[7]);meta<<"qpcFrequency="<<frequency.QuadPart<<"\nstartQpc="<<start<<"\nendQpc="<<Qpc()<<"\nacquiredDesktopImages="<<samples.size()<<"\nvalidStampImages="<<validCount<<"\nmissedAccumulatedDesktopImages="<<missed<<"\nwaitTimeouts="<<timeouts<<"\n";
        meta<<"Scope: small version-stamp crop only. QPC is desktop-image update time, not physical panel response. AccumulatedFrames > 1 means identities may have been missed.\n";
        meta<<"duplicationAccessLosses="<<accessLosses.size()<<"\n";
        meta<<"displayAwakeRequestSucceeded="<<(awake.previous!=0)<<"\n";
        meta<<"adapterVendorId="<<adapterDesc.VendorId<<"\nadapterDeviceId="<<adapterDesc.DeviceId<<"\noutputRect="<<outputDesc.DesktopCoordinates.left<<','<<outputDesc.DesktopCoordinates.top<<','<<outputDesc.DesktopCoordinates.right<<','<<outputDesc.DesktopCoordinates.bottom<<"\n";
        std::wofstream deviceMeta(std::wstring(argv[7])+L".device.txt");deviceMeta<<L"adapter="<<adapterDesc.Description<<L"\noutput="<<outputDesc.DeviceName<<L"\n";
        for(auto qpc:accessLosses)meta<<"accessLostQpc="<<qpc<<"\n";
        if(!captureError.empty())meta<<"captureError="<<captureError<<"\n";
        printf("Captured %zu desktop images, %zu valid path stamps, %llu missed accumulated updates\n",samples.size(),validCount,(unsigned long long)missed);
        if(!captureError.empty()){fprintf(stderr,"%s\n",captureError.c_str());return 1;}
        return validCount?0:3;
    } catch(const std::exception& error) {fprintf(stderr,"%s\n",error.what());return 1;}
}
