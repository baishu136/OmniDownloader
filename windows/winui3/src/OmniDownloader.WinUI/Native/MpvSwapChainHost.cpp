#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_3.h>
#include <wrl/client.h>
#include <mpv/render_gl.h>
#include <atomic>
#include <memory>
#include <thread>
#include <vector>
using Microsoft::WRL::ComPtr;

// WinUI 3 microsoft.ui.xaml.media.dxinterop.h (the UWP interface has a different IID).
struct __declspec(uuid("63aad0b8-7c24-40ff-85a8-640d944cc325")) PanelNative : IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SetSwapChain(IDXGISwapChain*) = 0;
};
namespace {
using Ptr = void*;
struct Angle {
    HMODULE egl = LoadLibraryExW(L"libEGL.dll", nullptr, LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    HMODULE gl = LoadLibraryExW(L"libGLESv2.dll", nullptr, LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    Ptr display{}, config{}, device{}, surface{}, context{};
    using Proc = Ptr(*)(const char*);
    Proc lookup = reinterpret_cast<Proc>(GetProcAddress(egl,"eglGetProcAddress"));
    template<class T> T get(const char* name) {
        Ptr p = reinterpret_cast<Ptr>(GetProcAddress(egl,name));
        return reinterpret_cast<T>(p ? p : lookup ? lookup(name) : nullptr);
    }
    static Ptr resolve(Ptr self,const char* name) {
        auto a = static_cast<Angle*>(self);
        auto fn = GetProcAddress(a->gl,name);
        return fn ? reinterpret_cast<Ptr>(fn) : a->lookup(name);
    }
    bool init(ID3D11Device* d) {
        if(!egl || !gl || !lookup) return false;
        auto create = get<Ptr(*)(int,Ptr,const intptr_t*)>("eglCreateDeviceANGLE");
        auto platform = get<Ptr(*)(int,Ptr,const int*)>("eglGetPlatformDisplayEXT");
        if(!create || !platform) return false;
        // EGL_D3D11_DEVICE_ANGLE, EGL_PLATFORM_DEVICE_EXT. Separate displays per player.
        device = create(0x33A1,d,nullptr);
        if(!device || !(display=platform(0x313F,device,nullptr))) return false;
        if(!get<int(*)(Ptr,int*,int*)>("eglInitialize")(display,nullptr,nullptr)) return false;
        int attributes[]={0x3033,1,0x3040,4,0x3024,8,0x3023,8,0x3022,8,0x3021,8,0x3038};
        int count=0;
        if(!get<int(*)(Ptr,int*,Ptr*,int,int*)>("eglChooseConfig")(display,attributes,&config,1,&count) || !count) return false;
        int version[]={0x3098,3,0x3038};
        context=get<Ptr(*)(Ptr,Ptr,Ptr,int*)>("eglCreateContext")(display,config,nullptr,version);
        return context!=nullptr;
    }
    void unbind() {
        if(!surface) return;
        get<int(*)(Ptr,Ptr,Ptr,Ptr)>("eglMakeCurrent")(display,nullptr,nullptr,nullptr);
        get<int(*)(Ptr,Ptr)>("eglDestroySurface")(display,surface);
        surface=nullptr;
    }
    bool bind(ID3D11Texture2D* texture) {
        // EGL_D3D_TEXTURE_ANGLE. Render on the same device without a CPU readback.
        surface=get<Ptr(*)(Ptr,int,Ptr,Ptr,const int*)>("eglCreatePbufferFromClientBuffer")(display,0x33A3,texture,config,nullptr);
        return surface && get<int(*)(Ptr,Ptr,Ptr,Ptr)>("eglMakeCurrent")(display,surface,surface,context);
    }
    ~Angle() {
        unbind();
        if(context) get<int(*)(Ptr,Ptr)>("eglDestroyContext")(display,context);
        if(display) get<int(*)(Ptr)>("eglTerminate")(display);
        if(device) get<int(*)(Ptr)>("eglReleaseDeviceANGLE")(device);
        if(gl) FreeLibrary(gl);
        if(egl) FreeLibrary(egl);
    }
};
using FramePresented = void (__cdecl*)();
struct Host {
    FramePresented firstFrame = nullptr;
    HMODULE lib=GetModuleHandleW(L"libmpv-2.dll");
#define MPV(name) decltype(&mpv_##name) name=reinterpret_cast<decltype(&mpv_##name)>(GetProcAddress(lib,"mpv_" #name))
    MPV(render_context_create);
    MPV(render_context_set_update_callback);
    MPV(render_context_update);
    MPV(render_context_get_info);
    MPV(render_context_render);
    MPV(render_context_free);
#undef MPV
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> immediate;
    ComPtr<IDXGISwapChain1> chain;
    HANDLE wake=CreateEventW(nullptr,FALSE,FALSE,nullptr);
    HANDLE ready=CreateEventW(nullptr,TRUE,FALSE,nullptr);
    std::thread thread;
    std::atomic<bool> stop{false};
    std::atomic<int> reqW{0};
    std::atomic<int> reqH{0};
    std::atomic<bool> sizeDirty{false};
    std::atomic<float> scaleX{1.0f};
    std::atomic<float> scaleY{1.0f};
    std::atomic<bool> scaleDirty{true};
    int mode=0;
    void applyMatrixScale(float sx,float sy) noexcept {
        if(sx<=0.0f) sx=1.0f;
        if(sy<=0.0f) sy=1.0f;
        ComPtr<IDXGISwapChain2> chain2;
        if(chain && SUCCEEDED(chain.As(&chain2))) {
            DXGI_MATRIX_3X2_F matrix{};
            matrix._11=1.0f/sx;
            matrix._22=1.0f/sy;
            chain2->SetMatrixTransform(&matrix);
        }
    }
    ~Host() {
        stop=true;
        SetEvent(wake);
        if(thread.joinable()) thread.join();
        CloseHandle(wake);
        CloseHandle(ready);
    }
    bool setup(int w,int h) {
        if(!wake || !ready || !render_context_create || !render_context_render ||
           !render_context_update || !render_context_free || !render_context_set_update_callback) return false;
        for(auto type:{D3D_DRIVER_TYPE_HARDWARE,D3D_DRIVER_TYPE_WARP})
            if(SUCCEEDED(D3D11CreateDevice(nullptr,type,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                nullptr,0,D3D11_SDK_VERSION,&device,nullptr,&immediate))) break;
        ComPtr<IDXGIDevice> dx;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        if(!device || FAILED(device.As(&dx)) || FAILED(dx->GetAdapter(&adapter)) ||
            FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) return false;
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width=w; desc.Height=h; desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count=1; desc.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount=2; desc.SwapEffect=DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
        desc.AlphaMode=DXGI_ALPHA_MODE_IGNORE;
        if(FAILED(factory->CreateSwapChainForComposition(device.Get(),&desc,nullptr,&chain))) return false;
        applyMatrixScale(scaleX.load(std::memory_order_relaxed),scaleY.load(std::memory_order_relaxed));
        return true;
    }
    static void notify(void* p) { SetEvent(static_cast<Host*>(p)->wake); }
    void run(mpv_handle* mpv,int w,int h) noexcept {
        Angle angle;
        mpv_render_context* renderer=nullptr;
        ComPtr<ID3D11Texture2D> buffer, target;
        // DXGI unbinds back buffers on Present. Keep ANGLE state independent of DXGI.
        auto bindTarget = [&]() {
            D3D11_TEXTURE2D_DESC desc{};
            buffer->GetDesc(&desc);
            desc.BindFlags=D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            desc.MiscFlags=0;
            return SUCCEEDED(device->CreateTexture2D(&desc,nullptr,&target)) && angle.bind(target.Get());
        };
        try {
            bool gpu=SUCCEEDED(chain->GetBuffer(0,IID_PPV_ARGS(&buffer))) && angle.init(device.Get()) && bindTarget();
            mpv_opengl_init_params init{Angle::resolve,&angle};
            mpv_render_param gl[]={{MPV_RENDER_PARAM_API_TYPE,(void*)MPV_RENDER_API_TYPE_OPENGL},
                {MPV_RENDER_PARAM_OPENGL_INIT_PARAMS,&init},{}};
            mpv_render_param sw[]={{MPV_RENDER_PARAM_API_TYPE,(void*)MPV_RENDER_API_TYPE_SW},{}};
            gpu=gpu && render_context_create(&renderer,mpv,gl)>=0;
            if(!gpu) {
                angle.unbind();
                if(render_context_create(&renderer,mpv,sw)<0) { SetEvent(ready); return; }
            }
            mode=gpu?1:2;
            render_context_set_update_callback(renderer,notify,this);
            SetEvent(ready);
            std::vector<unsigned> pixels;
            while(WaitForSingleObject(wake,INFINITE)==WAIT_OBJECT_0 && !stop) {
                bool resize=sizeDirty.exchange(false);
                int nw=reqW.load(std::memory_order_relaxed);
                int nh=reqH.load(std::memory_order_relaxed);
                bool dimsChanged=resize && nw>=2 && nh>=2 && (w!=nw || h!=nh);
                bool scaleChanged=scaleDirty.exchange(false);
                if(!(render_context_update(renderer)&MPV_RENDER_UPDATE_FRAME) && !dimsChanged && !scaleChanged) continue;
                if(dimsChanged) {
                    w=nw; h=nh;
                    angle.unbind();
                    buffer.Reset();
                    target.Reset();
                    immediate->Flush();
                    if(FAILED(chain->ResizeBuffers(0,w,h,DXGI_FORMAT_UNKNOWN,0)) ||
                        FAILED(chain->GetBuffer(0,IID_PPV_ARGS(&buffer))) || (gpu && !bindTarget())) break;
                }
                if(dimsChanged || scaleChanged) {
                    applyMatrixScale(scaleX.load(std::memory_order_relaxed),scaleY.load(std::memory_order_relaxed));
                }
                // Resize, scale and redraw requests can present an empty buffer before playback.
                mpv_render_frame_info info{};
                bool newFrame = firstFrame && render_context_get_info &&
                    render_context_get_info(renderer,{MPV_RENDER_PARAM_NEXT_FRAME_INFO,&info}) >= 0 &&
                    (info.flags & MPV_RENDER_FRAME_INFO_PRESENT) &&
                    !(info.flags & (MPV_RENDER_FRAME_INFO_REDRAW | MPV_RENDER_FRAME_INFO_REPEAT));
                if(gpu) {
                    mpv_opengl_fbo fbo{0,w,h,0};
                    int flip=0;
                    mpv_render_param params[]={{MPV_RENDER_PARAM_OPENGL_FBO,&fbo},{MPV_RENDER_PARAM_FLIP_Y,&flip},{}};
                    if(render_context_render(renderer,params)<0) continue;
                    reinterpret_cast<void(*)()>(Angle::resolve(&angle,"glFlush"))();
                    immediate->CopyResource(buffer.Get(),target.Get());
                } else {
                    pixels.resize(size_t(w)*h);
                    int dims[]={w,h};
                    size_t stride=size_t(w)*4;
                    mpv_render_param params[]={{MPV_RENDER_PARAM_SW_SIZE,dims},{MPV_RENDER_PARAM_SW_FORMAT,(void*)"bgr0"},
                        {MPV_RENDER_PARAM_SW_STRIDE,&stride},{MPV_RENDER_PARAM_SW_POINTER,pixels.data()},{}};
                    if(render_context_render(renderer,params)<0) continue;
                    immediate->UpdateSubresource(buffer.Get(),0,nullptr,pixels.data(),UINT(stride),0);
                }
                if(FAILED(chain->Present(1,0))) break;
                if(newFrame) {
                    firstFrame();
                    firstFrame = nullptr;
                }
            }
        } catch(...) { SetEvent(ready); }
        if(renderer) {
            render_context_set_update_callback(renderer,nullptr,nullptr);
            render_context_free(renderer);
        }
    }
};
}
extern "C" __declspec(dllexport) Host* OmniCreateVideoWithSignal(mpv_handle* mpv,int w,int h,FramePresented presented) noexcept {
    try {
        auto host=std::make_unique<Host>();
        if(!host->setup(w,h)) return nullptr;
        host->firstFrame=presented;
        host->thread=std::thread(&Host::run,host.get(),mpv,w,h);
        WaitForSingleObject(host->ready,INFINITE);
        return host->mode ? host.release() : nullptr;
    } catch(...) { return nullptr; }
}
extern "C" __declspec(dllexport) int OmniBindVideo(Host* host,IUnknown* panel) {
    ComPtr<PanelNative> target;
    if(!panel || FAILED(panel->QueryInterface(IID_PPV_ARGS(&target))) ||
        FAILED(target->SetSwapChain(host ? host->chain.Get() : nullptr))) return 0;
    if(host) {
        host->scaleDirty.store(true,std::memory_order_relaxed);
        SetEvent(host->wake);
    }
    return host ? host->mode : 1;
}
extern "C" __declspec(dllexport) void OmniResizeVideo(Host* host,int w,int h,float sx,float sy) {
    if(!host) return;
    host->reqW.store(w,std::memory_order_relaxed);
    host->reqH.store(h,std::memory_order_relaxed);
    host->sizeDirty.store(true,std::memory_order_relaxed);
    host->scaleX.store(sx>0.0f?sx:1.0f,std::memory_order_relaxed);
    host->scaleY.store(sy>0.0f?sy:1.0f,std::memory_order_relaxed);
    host->scaleDirty.store(true,std::memory_order_relaxed);
    SetEvent(host->wake);
}
extern "C" __declspec(dllexport) void OmniDestroyVideo(Host* host) { delete host; }
