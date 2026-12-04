// Diagnostic observer only: timestamp frames rendered for one owned HWND.
// Optional controlled-fixture input and one-shot PNGs are visual QA only.
#define NOMINMAX
#include <windows.h>
#include <algorithm>
#include <d3d11.h>
#include <dxgi.h>
#include <dwmapi.h>
#include <psapi.h>
#include <pdh.h>
#include <pdhmsg.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <fstream>
#include <filesystem>
#include <mutex>
#include <vector>
#include <iostream>
#include <set>
#include <wincodec.h>
#include <tlhelp32.h>
#include <atomic>
#include <mfplay.h>
#pragma comment(lib,"mfplay.lib")

using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;

static long long Now() { LARGE_INTEGER q, f; QueryPerformanceCounter(&q); QueryPerformanceFrequency(&f); return (long long)((long double)q.QuadPart * 10000000 / f.QuadPart); }
static unsigned long long Cpu(HANDLE process) { FILETIME c,e,k,u; if(!GetProcessTimes(process,&c,&e,&k,&u))return 0; return ((unsigned long long)k.dwHighDateTime<<32)+k.dwLowDateTime+((unsigned long long)u.dwHighDateTime<<32)+u.dwLowDateTime; }
static DWORD SessionDwm(DWORD target) {
    DWORD session=0;ProcessIdToSessionId(target,&session);auto snapshot=CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS,0);
    if(snapshot==INVALID_HANDLE_VALUE)return 0;PROCESSENTRY32W entry{};entry.dwSize=sizeof(entry);DWORD found=0;
    if(Process32FirstW(snapshot,&entry))do{DWORD current=0;if(_wcsicmp(entry.szExeFile,L"dwm.exe")==0&&ProcessIdToSessionId(entry.th32ProcessID,&current)&&current==session){found=entry.th32ProcessID;break;}}while(Process32NextW(snapshot,&entry));
    CloseHandle(snapshot);return found;
}

static void SavePng(std::wstring const& path, BYTE* pixels, UINT width, UINT height, UINT stride) {
    com_ptr<IWICImagingFactory> factory; check_hresult(CoCreateInstance(CLSID_WICImagingFactory,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(factory.put())));
    com_ptr<IWICStream> stream;check_hresult(factory->CreateStream(stream.put()));check_hresult(stream->InitializeFromFilename(path.c_str(),GENERIC_WRITE));
    com_ptr<IWICBitmapEncoder> encoder;check_hresult(factory->CreateEncoder(GUID_ContainerFormatPng,nullptr,encoder.put()));check_hresult(encoder->Initialize(stream.get(),WICBitmapEncoderNoCache));
    com_ptr<IWICBitmapFrameEncode> frame;check_hresult(encoder->CreateNewFrame(frame.put(),nullptr));check_hresult(frame->Initialize(nullptr));check_hresult(frame->SetSize(width,height));
    WICPixelFormatGUID format=GUID_WICPixelFormat32bppBGRA;check_hresult(frame->SetPixelFormat(&format));check_hresult(frame->WritePixels(height,stride,stride*height,pixels));check_hresult(frame->Commit());check_hresult(encoder->Commit());
}

static void SaveJpeg(std::wstring const& path, BYTE* pixels, UINT width, UINT height, UINT stride) {
    com_ptr<IWICImagingFactory> factory;check_hresult(CoCreateInstance(CLSID_WICImagingFactory,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(factory.put())));
    com_ptr<IWICBitmap> bitmap;check_hresult(factory->CreateBitmapFromMemory(width,height,GUID_WICPixelFormat32bppBGRA,stride,stride*height,pixels,bitmap.put()));
    com_ptr<IWICFormatConverter> converter;check_hresult(factory->CreateFormatConverter(converter.put()));check_hresult(converter->Initialize(bitmap.get(),GUID_WICPixelFormat24bppBGR,WICBitmapDitherTypeNone,nullptr,0,WICBitmapPaletteTypeCustom));
    com_ptr<IWICStream> stream;check_hresult(factory->CreateStream(stream.put()));check_hresult(stream->InitializeFromFilename(path.c_str(),GENERIC_WRITE));
    com_ptr<IWICBitmapEncoder> encoder;check_hresult(factory->CreateEncoder(GUID_ContainerFormatJpeg,nullptr,encoder.put()));check_hresult(encoder->Initialize(stream.get(),WICBitmapEncoderNoCache));
    com_ptr<IWICBitmapFrameEncode> frame;check_hresult(encoder->CreateNewFrame(frame.put(),nullptr));check_hresult(frame->Initialize(nullptr));check_hresult(frame->SetSize(width,height));
    WICPixelFormatGUID format=GUID_WICPixelFormat24bppBGR;check_hresult(frame->SetPixelFormat(&format));check_hresult(frame->WriteSource(converter.get(),nullptr));check_hresult(frame->Commit());check_hresult(encoder->Commit());
}

// Visual QA only: transparent HWND capture preserves alpha and omits the scene.
// Read only the displayed client rectangle over a verified synthetic underlay.
// Foreground must belong to the client or our non-overlapping focus fixture;
// every other overlapping window is rejected. Never enabled for performance runs.
struct ScenePixels { std::vector<BYTE> data; UINT width=0,height=0,stride=0; };
struct OwnedFixture {
    HWND window=nullptr;
    ~OwnedFixture(){if(window)DestroyWindow(window);}
};
static LRESULT CALLBACK FixtureProc(HWND window,UINT message,WPARAM w,LPARAM l) {
    if(message==WM_MOUSEACTIVATE)return GetPropW(window,L"OmniCaptureFocusFixture")?MA_ACTIVATE:MA_NOACTIVATE;
    if(message==WM_TIMER){InvalidateRect(window,nullptr,FALSE);return 0;}
    if(message==WM_PAINT){
        if(auto video=(IMFPMediaPlayer*)GetPropW(window,L"OmniFixtureVideo")){PAINTSTRUCT paint{};BeginPaint(window,&paint);EndPaint(window,&paint);video->UpdateVideo();return 0;}
        PAINTSTRUCT paint{};auto dc=BeginPaint(window,&paint);RECT bounds{};GetClientRect(window,&bounds);
        if(auto gradient=(INT_PTR)GetPropW(window,L"OmniFixtureGradient")) {
            auto target=(HWND)GetPropW(window,L"OmniFixtureTarget");RECT client{};GetClientRect(target,&client);
            POINT origin{};ClientToScreen(target,&origin);ScreenToClient(window,&origin);
            auto first=origin.x+64;auto span=std::max(1L,client.right-128);
            for(int x=0;x<bounds.right;x++) {
                auto v=std::clamp(MulDiv(x-first,255,span),0,255);
                for(int band=0;band<4;band++) {
                    auto color=gradient==1||band==0?RGB(v,v,v):band==1?RGB(v,v*v/255,v/5):band==2?RGB(v*15/100,v,v*65/100):RGB(v*35/100,v/4,v);
                    RECT strip{x,bounds.bottom*band/4,x+1,bounds.bottom*(band+1)/4};
                    SetDCBrushColor(dc,color);FillRect(dc,&strip,(HBRUSH)GetStockObject(DC_BRUSH));
                }
            }
            EndPaint(window,&paint);return 0;
        }
        COLORREF colors[]={RGB(38,89,142),RGB(168,103,72),RGB(64,128,104),RGB(171,157,112)};
        int shift=GetPropW(window,L"OmniFixtureDynamic")?(int)((GetTickCount64()/15)%240):0;
        bool black=GetPropW(window,L"OmniFixtureBlack")!=nullptr;
        for(int i=0;i<4;i++){RECT area{bounds.right*i/4,0,bounds.right*(i+1)/4,bounds.bottom};auto base=black?RGB(0,0,0):GetPropW(window,L"OmniFixtureBW")?RGB(i*85,i*85,i*85):colors[i];if(shift)base=RGB((GetRValue(base)+shift)%256,(GetGValue(base)+shift/2)%256,(GetBValue(base)+shift/3)%256);SetDCBrushColor(dc,base);FillRect(dc,&area,(HBRUSH)GetStockObject(DC_BRUSH));}
        auto pen=CreatePen(PS_SOLID,2,RGB(205,212,204));auto previous=SelectObject(dc,pen);
        if(!black)for(int x=shift%64;x<bounds.right;x+=64){MoveToEx(dc,x,0,nullptr);LineTo(dc,x,bounds.bottom);}
        SelectObject(dc,previous);DeleteObject(pen);EndPaint(window,&paint);return 0;
    }
    return DefWindowProcW(window,message,w,l);
}
static HWND CreateOwnedFixture(HWND target) {
    WNDCLASSW type{};type.lpfnWndProc=FixtureProc;type.hInstance=GetModuleHandleW(nullptr);type.lpszClassName=L"OmniCaptureOwnedFixture";RegisterClassW(&type);
    MONITORINFO monitor{sizeof(monitor)};if(!GetMonitorInfoW(MonitorFromWindow(target,MONITOR_DEFAULTTONEAREST),&monitor))throw std::runtime_error("No fixture monitor");
    // Ordinary windows can cascade under the taskbar after repeated launches.
    // Fix only this isolated QA target's position, never relax foreign-window
    // exclusion or delay the application's Activate/initialization sequence.
    RECT targetRect{};GetWindowRect(target,&targetRect);auto work=monitor.rcWork;
    SetWindowPos(target,nullptr,work.left+std::min(64,std::max(0,(int)(work.right-work.left-targetRect.right+targetRect.left))),work.top+std::min(64,std::max(0,(int)(work.bottom-work.top-targetRect.bottom+targetRect.top))),0,0,SWP_NOSIZE|SWP_NOZORDER|SWP_NOACTIVATE);
    auto r=monitor.rcMonitor;
    auto window=CreateWindowExW(WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW,type.lpszClassName,L"Omni capture fixture",WS_POPUP,r.left,r.top,r.right-r.left,r.bottom-r.top,nullptr,nullptr,type.hInstance,nullptr);
    if(!window)throw std::runtime_error("Own fixture creation failed");
    SetPropW(window,L"OmniCaptureOwnedFixture",(HANDLE)(uintptr_t)GetCurrentProcessId());
    SetPropW(window,L"OmniFixtureTarget",target);
    SetWindowPos(window,target,r.left,r.top,r.right-r.left,r.bottom-r.top,SWP_NOACTIVATE|SWP_SHOWWINDOW);UpdateWindow(window);return window;
}
static ScenePixels ReadOwnedScene(HWND target, HWND underlay, DWORD pid) {
    SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    DWORD owner=0;GetWindowThreadProcessId(underlay,&owner);
    DWORD foregroundOwner=0;GetWindowThreadProcessId(GetForegroundWindow(),&foregroundOwner);
    bool ownedFixture=owner==GetCurrentProcessId()&&GetPropW(underlay,L"OmniCaptureOwnedFixture")==(HANDLE)(uintptr_t)GetCurrentProcessId();
    static bool loggedFixture=false;
    if(ownedFixture&&!loggedFixture){loggedFixture=true;RECT r{},s{};GetWindowRect(target,&r);GetWindowRect(underlay,&s);std::cerr<<"fixture target "<<r.left<<','<<r.top<<','<<r.right<<','<<r.bottom<<" scene "<<s.left<<','<<s.top<<','<<s.right<<','<<s.bottom<<" foregroundPid "<<foregroundOwner<<" targetPid "<<pid<<'\n';}
    auto foreground=GetForegroundWindow();
    bool ownedFocus=ownedFixture&&foregroundOwner==GetCurrentProcessId()&&
        GetPropW(foreground,L"OmniCaptureFocusFixture")== (HANDLE)(uintptr_t)GetCurrentProcessId();
    if((owner!=pid&&!ownedFixture) || (foregroundOwner!=pid&&!ownedFocus) || foreground==underlay) return {};
    // Restoring the client changes its z-order but does not move our underlay.
    // Keep the synthetic scene directly behind the foreground owned window;
    // otherwise a foreign app can remain between them and every restore frame
    // is correctly rejected below. Never reorder while a foreign app is active.
    if(ownedFixture&&foregroundOwner==pid&&IsWindowVisible(target)&&!IsIconic(target)&&GetWindow(target,GW_HWNDNEXT)!=underlay)
        SetWindowPos(underlay,target,0,0,0,0,SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE);
    RECT client{},scene{};GetClientRect(target,&client);GetWindowRect(underlay,&scene);
    POINT origin{};ClientToScreen(target,&origin);
    if(origin.x<scene.left||origin.y<scene.top||origin.x+client.right>scene.right||origin.y+client.bottom>scene.bottom) return {};
    RECT captured{origin.x,origin.y,origin.x+client.right,origin.y+client.bottom};
    // Reject unrelated toast/overlay windows above the owned fixture as well.
    for(auto window=GetTopWindow(nullptr);window && window!=underlay;window=GetWindow(window,GW_HWNDNEXT)) {
        DWORD windowOwner=0;GetWindowThreadProcessId(window,&windowOwner);
        if(windowOwner==pid||!IsWindowVisible(window))continue;
        DWORD cloaked=0;if(SUCCEEDED(DwmGetWindowAttribute(window,DWMWA_CLOAKED,&cloaked,sizeof(cloaked)))&&cloaked)continue;
        RECT rect{},overlap{};if(GetWindowRect(window,&rect)&&IntersectRect(&overlap,&rect,&captured)){static bool loggedForeign=false;if(ownedFixture&&!loggedForeign){loggedForeign=true;std::cerr<<"overlapping foreign window PID "<<windowOwner<<" hwnd "<<(uintptr_t)window<<" rect "<<rect.left<<','<<rect.top<<','<<rect.right<<','<<rect.bottom<<" capture "<<captured.left<<','<<captured.top<<','<<captured.right<<','<<captured.bottom<<'\n';}return {};}
    }
    ScenePixels result;result.width=client.right;result.height=client.bottom;result.stride=result.width*4;
    auto screen=GetDC(nullptr);auto dc=CreateCompatibleDC(screen);BITMAPINFO info{};
    info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);info.bmiHeader.biWidth=result.width;info.bmiHeader.biHeight=-(LONG)result.height;info.bmiHeader.biPlanes=1;info.bmiHeader.biBitCount=32;info.bmiHeader.biCompression=BI_RGB;
    void* pixels=nullptr;auto bitmap=CreateDIBSection(screen,&info,DIB_RGB_COLORS,&pixels,nullptr,0);auto old=SelectObject(dc,bitmap);
    if(pixels&&BitBlt(dc,0,0,result.width,result.height,screen,origin.x,origin.y,SRCCOPY|CAPTUREBLT)) {
        // DIB-section memory is CPU-readable only after the observer's GDI
        // drawing batch completes. This never waits on the application's UI.
        GdiFlush();
        result.data.assign((BYTE*)pixels,(BYTE*)pixels+result.stride*result.height);
        for(size_t i=3;i<result.data.size();i+=4)result.data[i]=255;
    }
    SelectObject(dc,old);DeleteObject(bitmap);DeleteDC(dc);ReleaseDC(nullptr,screen);return result;
}

static int SetPrimaryRefresh(DWORD rate) {
    for(DWORD i=0;;i++) {
        DISPLAY_DEVICEW display{};display.cb=sizeof(display);if(!EnumDisplayDevicesW(nullptr,i,&display,0))break;
        if(!(display.StateFlags&DISPLAY_DEVICE_PRIMARY_DEVICE))continue;
        DEVMODEW current{};current.dmSize=sizeof(current);if(!EnumDisplaySettingsW(display.DeviceName,ENUM_CURRENT_SETTINGS,&current))return 3;
        if(current.dmDisplayFrequency==rate)return 0;
        for(DWORD mode=0;;mode++) {
            DEVMODEW desired{};desired.dmSize=sizeof(desired);if(!EnumDisplaySettingsW(display.DeviceName,mode,&desired))break;
            if(desired.dmPelsWidth!=current.dmPelsWidth||desired.dmPelsHeight!=current.dmPelsHeight||desired.dmBitsPerPel!=current.dmBitsPerPel||desired.dmDisplayFrequency!=rate)continue;
            if(ChangeDisplaySettingsExW(display.DeviceName,&desired,nullptr,CDS_TEST,nullptr)!=DISP_CHANGE_SUCCESSFUL)return 4;
            // Temporary desktop mode only: never persist a registry preference.
            return ChangeDisplaySettingsExW(display.DeviceName,&desired,nullptr,0,nullptr)==DISP_CHANGE_SUCCESSFUL?0:5;
        }
    }
    return 6;
}

int wmain(int argc, wchar_t** argv) {
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    if(argc==3 && std::wstring(argv[1])==L"--refresh")return SetPrimaryRefresh(wcstoul(argv[2],nullptr,10));
    if(argc==4 && std::wstring(argv[1])==L"--restore-after") {auto parent=OpenProcess(SYNCHRONIZE,FALSE,wcstoul(argv[2],nullptr,10));if(parent){WaitForSingleObject(parent,INFINITE);CloseHandle(parent);}return SetPrimaryRefresh(wcstoul(argv[3],nullptr,10));}
    if(argc==2 && std::wstring(argv[1])==L"--displays") {
        std::wcout<<L"device,x,y,width,height,hz,availableHz\n";
        for(DWORD i=0;;i++){DISPLAY_DEVICEW d{};d.cb=sizeof(d);if(!EnumDisplayDevicesW(nullptr,i,&d,0))break;if(!(d.StateFlags&DISPLAY_DEVICE_ATTACHED_TO_DESKTOP))continue;DEVMODEW current{};current.dmSize=sizeof(current);if(!EnumDisplaySettingsW(d.DeviceName,ENUM_CURRENT_SETTINGS,&current))continue;std::set<DWORD> rates;for(DWORD m=0;;m++){DEVMODEW mode{};mode.dmSize=sizeof(mode);if(!EnumDisplaySettingsW(d.DeviceName,m,&mode))break;if(mode.dmPelsWidth==current.dmPelsWidth && mode.dmPelsHeight==current.dmPelsHeight && mode.dmDisplayFrequency>1)rates.insert(mode.dmDisplayFrequency);}std::wcout<<d.DeviceName<<L","<<current.dmPosition.x<<L","<<current.dmPosition.y<<L","<<current.dmPelsWidth<<L","<<current.dmPelsHeight<<L","<<current.dmDisplayFrequency<<L",";bool first=true;for(auto rate:rates){if(!first)std::wcout<<L"|";first=false;std::wcout<<rate;}std::wcout<<L"\n";}
        return 0;
    }
    if(argc != 5) { std::cerr<<"capture_motion HWND PID output-prefix stop-file\n"; return 2; }
    try {
        init_apartment(apartment_type::multi_threaded);
        HWND hwnd=(HWND)_wcstoui64(argv[1],nullptr,10); DWORD pid=wcstoul(argv[2],nullptr,10), owner=0;
        GetWindowThreadProcessId(hwnd,&owner); if(owner!=pid)throw std::runtime_error("Capture target PID does not own HWND");
        std::filesystem::path prefix=argv[3], stop=argv[4];
        HANDLE process=OpenProcess(SYNCHRONIZE|PROCESS_QUERY_INFORMATION|PROCESS_VM_READ,FALSE,pid);
        if(!process)throw std::runtime_error("Target process unavailable");
        auto dwmPid=SessionDwm(pid);auto dwmProcess=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,dwmPid);
        com_ptr<ID3D11Device> nativeDevice;
        check_hresult(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,nullptr,0,D3D11_SDK_VERSION,nativeDevice.put(),nullptr,nullptr));
        auto dxgi=nativeDevice.as<IDXGIDevice>(); com_ptr<::IInspectable> inspectable;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.get(),inspectable.put()));
        auto device=inspectable.as<IDirect3DDevice>();
        wchar_t sceneValue[64]{};HWND scene=nullptr;OwnedFixture fixture, focusFixture;
        if(GetEnvironmentVariableW(L"OMNI_CAPTURE_SCENE_HWND",sceneValue,64)) {
            scene=(HWND)_wcstoui64(sceneValue,nullptr,10);DWORD sceneOwner=0;GetWindowThreadProcessId(scene,&sceneOwner);
            if(sceneOwner!=pid)throw std::runtime_error("Scene underlay is not owned by test PID");
        }
        if(GetEnvironmentVariableW(L"OMNI_CAPTURE_CREATE_SCENE",sceneValue,64)&&std::wstring(sceneValue)==L"1"){
            if(scene)throw std::runtime_error("Choose one owned scene source");
            fixture.window=scene=CreateOwnedFixture(hwnd);
        }
        {std::ofstream armed(prefix.wstring()+L"-armed.json");armed<<"{\"armed\":true}";}
        for(int i=0;!IsWindowVisible(hwnd);i++){if(i>150000||WaitForSingleObject(process,0)==WAIT_OBJECT_0)throw std::runtime_error("Target window was not shown");Sleep(2);}
        if(fixture.window){SetWindowPos(fixture.window,hwnd,0,0,0,0,SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE);SetForegroundWindow(hwnd);}
        // Screenshot/recording QA reads only the displayed client rectangle
        // over our verified fixture. It never records a monitor source frame.
        wchar_t sceneOnlyValue[8]{};
        if(GetEnvironmentVariableW(L"OMNI_CAPTURE_SCENE_ONLY",sceneOnlyValue,8)&&std::wstring(sceneOnlyValue)==L"1") {
            if(!scene)throw std::runtime_error("Displayed-client QA requires an owned fixture");
            wchar_t directoryValue[32768]{};std::filesystem::path directory;
            if(GetEnvironmentVariableW(L"OMNI_CAPTURE_VIDEO_DIR",directoryValue,32768)){directory=directoryValue;std::filesystem::create_directories(directory);}
            std::vector<std::pair<long long,std::string>> recorded;unsigned long long lastHash=0;
            std::ofstream samples;
            if(!directory.empty()){samples.open(directory/L"samples.csv");samples<<"qpc100ns,valid,width,height,hash,minChannel,maxChannel\n";}
            com_ptr<IMFPMediaPlayer> video;
            HWND videoWindow=nullptr;
            wchar_t fixtureOnlyValue[8]{};bool fixtureOnly=GetEnvironmentVariableW(L"OMNI_CAPTURE_FIXTURE_ONLY",fixtureOnlyValue,8)&&std::wstring(fixtureOnlyValue)==L"1";
            while(!std::filesystem::exists(stop)&&WaitForSingleObject(process,0)!=WAIT_OBJECT_0) {
                MSG message{};while(PeekMessageW(&message,nullptr,0,0,PM_REMOVE)){TranslateMessage(&message);DispatchMessageW(&message);}
                auto command=std::filesystem::path(prefix.wstring()+L"-fixture-command.txt");
                if(fixture.window&&std::filesystem::exists(command)) {
                    std::ifstream input(command);std::string mode;std::getline(input,mode);input.close();
                    std::error_code commandError;std::filesystem::remove(command,commandError);
                    if(commandError)continue; // A legacy producer may still hold its write handle.
                    if(mode=="inactive"||mode=="focus") {
                        HWND destination=hwnd;
                        if(mode=="inactive") {
                            if(!focusFixture.window) {
                                MONITORINFO monitor{sizeof(monitor)};
                                if(!GetMonitorInfoW(MonitorFromWindow(hwnd,MONITOR_DEFAULTTONEAREST),&monitor))throw std::runtime_error("Focus fixture monitor unavailable");
                                RECT bounds=monitor.rcWork,client{},overlap{};GetWindowRect(hwnd,&client);
                                RECT position{bounds.right-185,bounds.bottom-95,bounds.right-5,bounds.bottom-15};
                                if(IntersectRect(&overlap,&position,&client))throw std::runtime_error("No safe focus-fixture area outside client");
                                focusFixture.window=CreateWindowExW(WS_EX_TOOLWINDOW,L"OmniCaptureOwnedFixture",L"Owned focus fixture",WS_POPUP|WS_CAPTION,position.left,position.top,180,80,nullptr,nullptr,GetModuleHandleW(nullptr),nullptr);
                                if(!focusFixture.window)throw std::runtime_error("Focus fixture creation failed");
                                SetPropW(focusFixture.window,L"OmniCaptureFocusFixture",(HANDLE)(uintptr_t)GetCurrentProcessId());
                            }
                            destination=focusFixture.window;
                        }
                        SetWindowPos(destination,HWND_TOP,0,0,0,0,SWP_NOMOVE|SWP_NOSIZE|SWP_SHOWWINDOW);
                        SetForegroundWindow(destination);
                        RECT destinationClient{};GetClientRect(destination,&destinationClient);
                        POINT click{mode=="inactive"?30:destinationClient.right-40,mode=="inactive"?15:destinationClient.bottom-80};ClientToScreen(destination,&click);
                        // Do not repeatedly click the title bar: rapid focus QA
                        // would become a real double-click/maximize operation.
                        if(GetForegroundWindow()!=destination&&GetAncestor(WindowFromPoint(click),GA_ROOT)==destination) {
                            POINT previous{};GetCursorPos(&previous);SetCursorPos(click.x,click.y);
                            INPUT inputs[2]{};inputs[0].type=inputs[1].type=INPUT_MOUSE;inputs[0].mi.dwFlags=MOUSEEVENTF_LEFTDOWN;inputs[1].mi.dwFlags=MOUSEEVENTF_LEFTUP;SendInput(2,inputs,sizeof(INPUT));SetCursorPos(previous.x,previous.y);
                        }
                        if(mode=="focus")SetWindowPos(fixture.window,hwnd,0,0,0,0,SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE);
                        std::ofstream state(prefix.wstring()+L"-focus-state.json");
                        state<<"{\"requested\":\""<<mode<<"\",\"foreground\":"<<(uintptr_t)GetForegroundWindow()<<",\"target\":"<<(uintptr_t)hwnd<<",\"fixture\":"<<(uintptr_t)focusFixture.window<<"}";
                        continue;
                    }
                    if(mode=="black")SetPropW(fixture.window,L"OmniFixtureBlack",(HANDLE)1);else RemovePropW(fixture.window,L"OmniFixtureBlack");
                    if(mode=="gradient-bw"||mode=="gradient-color")SetPropW(fixture.window,L"OmniFixtureGradient",(HANDLE)(INT_PTR)(mode=="gradient-bw"?1:2));
                    else if(mode!="focus")RemovePropW(fixture.window,L"OmniFixtureGradient");
                    if(mode!="video"&&video){RemovePropW(videoWindow,L"OmniFixtureVideo");video->Shutdown();video=nullptr;DestroyWindow(videoWindow);videoWindow=nullptr;}
                    if(mode=="video") {
                        wchar_t media[32768]{};if(!GetEnvironmentVariableW(L"OMNI_CAPTURE_FIXTURE_VIDEO",media,32768)||!std::filesystem::is_regular_file(media))throw std::runtime_error("Owned local video fixture missing");
                        KillTimer(fixture.window,1);RemovePropW(fixture.window,L"OmniFixtureDynamic");
                        RECT client{};GetClientRect(fixture.window,&client);
                        videoWindow=CreateWindowExW(0,L"OmniCaptureOwnedFixture",L"Owned video surface",WS_CHILD|WS_VISIBLE,0,0,client.right,client.bottom,fixture.window,nullptr,GetModuleHandleW(nullptr),nullptr);
                        if(!videoWindow)throw std::runtime_error("Owned video surface creation failed");
                        check_hresult(MFPCreateMediaPlayer(media,TRUE,0,nullptr,videoWindow,video.put()));video->SetVolume(0);SetPropW(videoWindow,L"OmniFixtureVideo",video.get());
                        std::ofstream ready(prefix.wstring()+L"-video-ready.json");ready<<"{\"mediaFoundationPlayer\":true}";
                    }
                    else if(mode=="dynamic"){RemovePropW(fixture.window,L"OmniFixtureBW");SetPropW(fixture.window,L"OmniFixtureDynamic",(HANDLE)1);SetTimer(fixture.window,1,16,nullptr);}
                    else {KillTimer(fixture.window,1);RemovePropW(fixture.window,L"OmniFixtureDynamic");if(mode=="bw")SetPropW(fixture.window,L"OmniFixtureBW",(HANDLE)1);else RemovePropW(fixture.window,L"OmniFixtureBW");}
                    InvalidateRect(fixture.window,nullptr,FALSE);
                }
                if(fixtureOnly){Sleep(8);continue;}
                auto shot=ReadOwnedScene(hwnd,scene,pid);
                auto request=std::filesystem::path(prefix.wstring()+L"-snapshot-request.txt");
                if(!shot.data.empty()) {
                    auto ready=std::filesystem::path(prefix.wstring()+L"-ready.json");if(!std::filesystem::exists(ready)){std::ofstream output(ready);output<<"{\"ready\":true,\"source\":\"owned displayed client only\"}";}
                    if(std::filesystem::exists(request)) {
                        std::wifstream input(request);std::wstring name;std::getline(input,name);input.close();std::filesystem::remove(request);
                        if(!name.empty()&&std::filesystem::path(name).filename()==std::filesystem::path(name))SavePng((prefix.parent_path()/name).wstring(),shot.data.data(),shot.width,shot.height,shot.stride);
                    }
                    if(!directory.empty()) {
                        unsigned long long hash=1469598103934665603ull;
                        BYTE minimum=255,maximum=0;
                        for(UINT y=0;y<shot.height;y+=8)for(UINT x=0;x<shot.width;x+=8){auto pixel=shot.data.data()+y*shot.stride+x*4;hash=(hash^*(unsigned int*)pixel)*1099511628211ull;for(int channel=0;channel<3;channel++){minimum=std::min(minimum,pixel[channel]);maximum=std::max(maximum,pixel[channel]);}}
                        samples<<Now()<<",1,"<<shot.width<<','<<shot.height<<','<<hash<<','<<(int)minimum<<','<<(int)maximum<<'\n';
                        if(recorded.empty()||hash!=lastHash){auto file=std::to_string(recorded.size())+".jpg";auto time=Now();SaveJpeg((directory/file).wstring(),shot.data.data(),shot.width,shot.height,shot.stride);recorded.push_back({time,file});lastHash=hash;}
                    }
                }
                else if(samples.is_open())samples<<Now()<<",0,0,0,0,0,0\n";
                Sleep(8);
            }
            if(!directory.empty()){std::ofstream output(directory/L"frames.csv");output<<"qpc100ns,file\n";for(auto const& frame:recorded)output<<frame.first<<','<<frame.second<<'\n';output<<Now()<<",\n";}
            if(video){RemovePropW(videoWindow,L"OmniFixtureVideo");video->Shutdown();video=nullptr;DestroyWindow(videoWindow);}
            CloseHandle(process);return 0;
        }
        GraphicsCaptureItem item{nullptr};
        auto interop=get_activation_factory<GraphicsCaptureItem,IGraphicsCaptureItemInterop>();
        check_hresult(interop->CreateForWindow(hwnd,guid_of<GraphicsCaptureItem>(),put_abi(item)));
        auto pool=Direct3D11CaptureFramePool::CreateFreeThreaded(device,DirectXPixelFormat::B8G8R8A8UIntNormalized,3,item.Size());
        com_ptr<ID3D11DeviceContext> context; nativeDevice->GetImmediateContext(context.put());
        com_ptr<ID3D11Texture2D> staging; D3D11_TEXTURE2D_DESC stagingDesc{};
        struct FrameSample { long long time; unsigned long long hash; double green,mean,black,white; };
        double scale=GetDpiForWindow(hwnd)/96.0;
        std::mutex mutex; std::vector<FrameSample> frames;std::wstring snapshot;
        wchar_t videoPath[32768]{};std::filesystem::path videoDir;
        if(GetEnvironmentVariableW(L"OMNI_CAPTURE_VIDEO_DIR",videoPath,32768)){videoDir=videoPath;std::filesystem::create_directories(videoDir);}
        std::vector<std::pair<long long,std::string>> recorded;unsigned long long recordedHash=0;
        std::atomic<bool> sceneLoopRunning=false;
        auto token=pool.FrameArrived([&](auto const& sender,auto const&) {
            while(auto frame=sender.TryGetNextFrame()) {
                auto t=frame.SystemRelativeTime().count();
                auto access=frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
                com_ptr<ID3D11Texture2D> texture; check_hresult(access->GetInterface(__uuidof(ID3D11Texture2D),texture.put_void()));
                D3D11_TEXTURE2D_DESC desc{};texture->GetDesc(&desc);
                std::lock_guard lock(mutex);
                if(!staging || desc.Width!=stagingDesc.Width || desc.Height!=stagingDesc.Height) {
                    staging=nullptr;stagingDesc=desc;stagingDesc.Usage=D3D11_USAGE_STAGING;stagingDesc.BindFlags=0;stagingDesc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;stagingDesc.MiscFlags=0;
                    check_hresult(nativeDevice->CreateTexture2D(&stagingDesc,nullptr,staging.put()));
                }
                context->CopyResource(staging.get(),texture.get());D3D11_MAPPED_SUBRESOURCE mapped{};
                check_hresult(context->Map(staging.get(),0,D3D11_MAP_READ,0,&mapped));
                unsigned long long hash=1469598103934665603ull;
                double sum=0,black=0,white=0,sampled=0;
                auto size=frame.ContentSize();
                for(UINT y=0;y<std::min(desc.Height,(UINT)size.Height);y+=8)
                    for(UINT x=0;x<std::min(desc.Width,(UINT)size.Width);x+=8) {
                        auto pixel=*(unsigned int*)((BYTE*)mapped.pData+y*mapped.RowPitch+x*4);hash=(hash^pixel)*1099511628211ull;
                        auto p=(BYTE*)&pixel;sum+=(p[0]+p[1]+p[2])/3.0;black+=(p[3]>250&&p[0]<3&&p[1]<3&&p[2]<3);white+=(p[3]>250&&p[0]>252&&p[1]>252&&p[2]>252);sampled++;
                    }
                double green=0;unsigned count=0;
                int cx=size.Width-(int)(104*scale),cy=size.Height-(int)(48*scale);
                for(int y=cy-4;y<cy+4;y++)for(int x=cx-4;x<cx+4;x++)if(x>=0&&y>=0&&x<(int)desc.Width&&y<(int)desc.Height){auto p=(BYTE*)mapped.pData+y*mapped.RowPitch+x*4;green+=(int)p[1]-(int)p[2];count++;}
                if(!snapshot.empty()){
                    if(scene){auto shot=ReadOwnedScene(hwnd,scene,pid);if(!shot.data.empty()){SavePng(snapshot,shot.data.data(),shot.width,shot.height,shot.stride);snapshot.clear();}}
                    else {SavePng(snapshot,(BYTE*)mapped.pData,std::min(desc.Width,(UINT)size.Width),std::min(desc.Height,(UINT)size.Height),mapped.RowPitch);snapshot.clear();}
                }
                // Optional HWND-only recording. Encoding is offline and never
                // enabled during performance measurements or in the application.
                if(!videoDir.empty()&&(!scene||!sceneLoopRunning.load())&&(recorded.empty()||(t-recorded.back().first>=166666&&hash!=recordedHash))) {
                    auto filename=std::to_string(recorded.size())+".jpg";
                    if(scene) {
                        auto shot=ReadOwnedScene(hwnd,scene,pid);
                        if(!shot.data.empty()){SaveJpeg((videoDir/filename).wstring(),shot.data.data(),shot.width,shot.height,shot.stride);recorded.push_back({Now(),filename});recordedHash=hash;}
                    } else {
                        SaveJpeg((videoDir/filename).wstring(),(BYTE*)mapped.pData,std::min(desc.Width,(UINT)size.Width),std::min(desc.Height,(UINT)size.Height),mapped.RowPitch);
                        recorded.push_back({t,filename});recordedHash=hash;
                    }
                }
                context->Unmap(staging.get(),0);frames.push_back({t,hash,count?green/count:0,sampled?sum/sampled:0,sampled?black/sampled:0,sampled?white/sampled:0});frame.Close();
            }
        });
        auto session=pool.CreateCaptureSession(item); session.IsCursorCaptureEnabled(false);
        // Start frame delivery before the comparatively slow PDH counter setup.
        // HWND capture requires visibility; do not delay the product's entrance.
        session.StartCapture();
        PDH_HQUERY query=nullptr; PDH_HCOUNTER gpu=nullptr;
        bool gpuAvailable=PdhOpenQueryW(nullptr,0,&query)==ERROR_SUCCESS && PdhAddEnglishCounterW(query,L"\\GPU Engine(*)\\Utilization Percentage",0,&gpu)==ERROR_SUCCESS;
        if(gpuAvailable)PdhCollectQueryData(query);
        DWM_TIMING_INFO timing{}; timing.cbSize=sizeof(timing); DwmGetCompositionTimingInfo(nullptr,&timing);
        std::ofstream samples(prefix.wstring()+L"-resources.csv"); samples<<"qpc100ns,cpu100ns,workingSetBytes,privateBytes,gpuEnginePercent,dwmCpu100ns,dwmGpuEnginePercent\n";
        {std::ofstream ready(prefix.wstring()+L"-ready.json"); ready<<"{\"refreshNumerator\":"<<timing.rateRefresh.uiNumerator<<",\"refreshDenominator\":"<<timing.rateRefresh.uiDenominator<<",\"captureSupported\":true,\"changedFrameHashes\":true,\"gpuCountersAvailable\":"<<(gpuAvailable?"true":"false")<<"}";}
        std::wstring pidMarker=L"pid_"+std::to_wstring(pid)+L"_";
        std::wstring dwmMarker=L"pid_"+std::to_wstring(dwmPid)+L"_";
        sceneLoopRunning=true;long long lastScene=0,lastResources=0;
        while(!std::filesystem::exists(stop) && WaitForSingleObject(process,0)!=WAIT_OBJECT_0) {
            MSG message{};while(PeekMessageW(&message,nullptr,0,0,PM_REMOVE)){TranslateMessage(&message);DispatchMessageW(&message);}
            auto request=std::filesystem::path(prefix.wstring()+L"-snapshot-request.txt");
            if(std::filesystem::exists(request)){
                std::wifstream input(request);std::wstring requested;std::getline(input,requested);input.close();std::filesystem::remove(request);
                if(!requested.empty()){
                    auto path=(prefix.parent_path()/requested).wstring();
                    auto shot=scene?ReadOwnedScene(hwnd,scene,pid):ScenePixels{};
                    if(!shot.data.empty())SavePng(path,shot.data.data(),shot.width,shot.height,shot.stride);
                    else {std::lock_guard lock(mutex);snapshot=path;}
                }
            }
            if(scene&&!videoDir.empty()&&Now()-lastScene>=166666) {
                lastScene=Now();auto shot=ReadOwnedScene(hwnd,scene,pid);
                if(!shot.data.empty()) {
                    unsigned long long hash=1469598103934665603ull;
                    for(UINT y=0;y<shot.height;y+=8)for(UINT x=0;x<shot.width;x+=8)hash=(hash^*(unsigned int*)(shot.data.data()+y*shot.stride+x*4))*1099511628211ull;
                    std::lock_guard lock(mutex);
                    if(recorded.empty()||hash!=recordedHash) {
                        auto filename=std::to_string(recorded.size())+".jpg";auto timestamp=Now();
                        SaveJpeg((videoDir/filename).wstring(),shot.data.data(),shot.width,shot.height,shot.stride);recorded.push_back({timestamp,filename});recordedHash=hash;
                    }
                }
            }
            if(Now()-lastResources<1000000){Sleep(scene&&!videoDir.empty()?8:50);continue;}
            lastResources=Now();
            PROCESS_MEMORY_COUNTERS_EX memory{}; memory.cb=sizeof(memory); GetProcessMemoryInfo(process,(PROCESS_MEMORY_COUNTERS*)&memory,sizeof(memory));
            double utilization=0,dwmUtilization=0; bool valid=false,dwmValid=false;
            if(gpuAvailable && PdhCollectQueryData(query)==ERROR_SUCCESS) {
                DWORD size=0,count=0;
                if(PdhGetFormattedCounterArrayW(gpu,PDH_FMT_DOUBLE,&size,&count,nullptr)==PDH_MORE_DATA) {
                    std::vector<BYTE> buffer(size); auto data=(PDH_FMT_COUNTERVALUE_ITEM_W*)buffer.data();
                    if(PdhGetFormattedCounterArrayW(gpu,PDH_FMT_DOUBLE,&size,&count,data)==ERROR_SUCCESS)
                        for(DWORD i=0;i<count;i++) if(data[i].FmtValue.CStatus==ERROR_SUCCESS) {
                            auto name=std::wstring(data[i].szName);
                            if(name.find(pidMarker)!=std::wstring::npos){utilization+=data[i].FmtValue.doubleValue;valid=true;}
                            if(dwmPid&&name.find(dwmMarker)!=std::wstring::npos){dwmUtilization+=data[i].FmtValue.doubleValue;dwmValid=true;}
                        }
                }
            }
            samples<<Now()<<','<<Cpu(process)<<','<<memory.WorkingSetSize<<','<<memory.PrivateUsage<<',';if(valid)samples<<utilization;samples<<',';if(dwmProcess)samples<<Cpu(dwmProcess);samples<<',';if(dwmValid)samples<<dwmUtilization;samples<<'\n';
            Sleep(scene&&!videoDir.empty()?8:100);
        }
        session.Close(); pool.FrameArrived(token); pool.Close();
        if(!videoDir.empty()) {std::ofstream output(videoDir/L"frames.csv");output<<"qpc100ns,file\n";std::lock_guard lock(mutex);for(auto const& frame:recorded)output<<frame.first<<','<<frame.second<<'\n';output<<Now()<<",\n";}
        {std::ofstream output(prefix.wstring()+L"-frames.csv"); output<<"qpc100ns,pixelHash,feedbackGreen,meanRgb,nearBlackFraction,nearWhiteFraction\n"; std::lock_guard lock(mutex); for(auto f:frames)output<<f.time<<','<<f.hash<<','<<f.green<<','<<f.mean<<','<<f.black<<','<<f.white<<'\n';}
        if(query)PdhCloseQuery(query);if(dwmProcess)CloseHandle(dwmProcess);CloseHandle(process);return 0;
    } catch(hresult_error const& e) {std::cerr<<to_string(e.message())<<"\n";return 1;}
      catch(std::exception const& e) {std::cerr<<e.what()<<"\n";return 1;}
}
