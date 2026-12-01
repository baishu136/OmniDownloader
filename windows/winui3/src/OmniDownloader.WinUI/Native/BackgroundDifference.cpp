// Public D3D11/Win2D interop. Only a four-byte change flag is read back;
// captured background textures never leave GPU memory.
#include <windows.h>
#include <d3d11_1.h>
#include <d2d1_1.h>
#include <dxgi.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/base.h>
#include <Microsoft.Graphics.Canvas.native.h>

using winrt::com_ptr;
using winrt::check_hresult;
namespace {
struct Difference {
    com_ptr<ID2D1Multithread> multithread;
    com_ptr<ID3D11DeviceContext1> context;
    com_ptr<ID3DDeviceContextState> computeState;
    com_ptr<ID3D11ComputeShader> shader;
    com_ptr<ID3D11ShaderResourceView> first,second;
    com_ptr<ID3D11Buffer> flag,readback,constants;
    com_ptr<ID3D11UnorderedAccessView> output;
    com_ptr<ID3D11Query> done;
    UINT width=0,height=0;
};
struct DeviceLock {
    ID2D1Multithread* value;
    explicit DeviceLock(ID2D1Multithread* value):value(value){value->Enter();}
    ~DeviceLock(){value->Leave();}
};
com_ptr<ID3D11Texture2D> Texture(IInspectable* bitmap) {
    com_ptr<ABI::Microsoft::Graphics::Canvas::ICanvasResourceWrapperNative> wrapper;
    check_hresult(bitmap->QueryInterface(wrapper.put()));
    com_ptr<ID2D1Bitmap1> native;check_hresult(wrapper->GetNativeResource(nullptr,96,IID_PPV_ARGS(native.put())));
    com_ptr<IDXGISurface> surface;check_hresult(native->GetSurface(surface.put()));
    com_ptr<ID3D11Texture2D> texture;check_hresult(surface->QueryInterface(texture.put()));return texture;
}
}
extern "C" __declspec(dllexport) HRESULT __stdcall OmniCreateDifference(
    IInspectable* canvasDevice,IInspectable* current,IInspectable* previous,
    BYTE const* code,int length,void** result) noexcept {
    if(!canvasDevice||!current||!previous||!code||length<1||!result)return E_INVALIDARG;
    *result=nullptr;
    try {
        auto state=std::make_unique<Difference>();
        com_ptr<ABI::Microsoft::Graphics::Canvas::ICanvasResourceWrapperNative> wrapper;
        check_hresult(canvasDevice->QueryInterface(wrapper.put()));
        com_ptr<ID2D1Device> d2d;check_hresult(wrapper->GetNativeResource(nullptr,96,IID_PPV_ARGS(d2d.put())));
        com_ptr<ID2D1Factory> factory;d2d->GetFactory(factory.put());
        check_hresult(factory->QueryInterface(state->multithread.put()));
        DeviceLock lock(state->multithread.get());
        com_ptr<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess> access;
        check_hresult(canvasDevice->QueryInterface(access.put()));
        com_ptr<ID3D11Device> device;check_hresult(access->GetInterface(IID_PPV_ARGS(device.put())));
        com_ptr<ID3D11DeviceContext> context;device->GetImmediateContext(context.put());
        check_hresult(context->QueryInterface(state->context.put()));
        com_ptr<ID3D11Device1> device1;check_hresult(device->QueryInterface(device1.put()));
        auto feature=device->GetFeatureLevel();
        auto flags=(device->GetCreationFlags()&D3D11_CREATE_DEVICE_SINGLETHREADED)?D3D11_1_CREATE_DEVICE_CONTEXT_STATE_SINGLETHREADED:0;
        check_hresult(device1->CreateDeviceContextState(flags,&feature,1,D3D11_SDK_VERSION,__uuidof(ID3D11Device),nullptr,state->computeState.put()));
        check_hresult(device->CreateComputeShader(code,length,nullptr,state->shader.put()));
        auto a=Texture(current),b=Texture(previous);D3D11_TEXTURE2D_DESC size{};a->GetDesc(&size);state->width=size.Width;state->height=size.Height;
        check_hresult(device->CreateShaderResourceView(a.get(),nullptr,state->first.put()));
        check_hresult(device->CreateShaderResourceView(b.get(),nullptr,state->second.put()));
        D3D11_BUFFER_DESC buffer{};buffer.ByteWidth=16;buffer.Usage=D3D11_USAGE_DEFAULT;buffer.BindFlags=D3D11_BIND_UNORDERED_ACCESS;buffer.MiscFlags=D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS;
        check_hresult(device->CreateBuffer(&buffer,nullptr,state->flag.put()));
        D3D11_UNORDERED_ACCESS_VIEW_DESC view{};view.Format=DXGI_FORMAT_R32_TYPELESS;view.ViewDimension=D3D11_UAV_DIMENSION_BUFFER;view.Buffer.NumElements=4;view.Buffer.Flags=D3D11_BUFFER_UAV_FLAG_RAW;
        check_hresult(device->CreateUnorderedAccessView(state->flag.get(),&view,state->output.put()));
        buffer.Usage=D3D11_USAGE_STAGING;buffer.BindFlags=0;buffer.MiscFlags=0;buffer.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        check_hresult(device->CreateBuffer(&buffer,nullptr,state->readback.put()));
        buffer.ByteWidth=144;buffer.Usage=D3D11_USAGE_DEFAULT;buffer.BindFlags=D3D11_BIND_CONSTANT_BUFFER;buffer.CPUAccessFlags=0;
        check_hresult(device->CreateBuffer(&buffer,nullptr,state->constants.put()));
        D3D11_QUERY_DESC query{D3D11_QUERY_EVENT,0};check_hresult(device->CreateQuery(&query,state->done.put()));
        *result=state.release();return S_OK;
    }catch(...){return winrt::to_hresult();}
}
extern "C" __declspec(dllexport) HRESULT __stdcall OmniBeginDifference(void* handle,UINT const* regions,int count) noexcept {
    if(!handle||count<0||count>8||(count>0&&!regions))return E_INVALIDARG;
    auto& s=*static_cast<Difference*>(handle);DeviceLock lock(s.multithread.get());auto c=s.context.get();
    // Preserve the entire D2D/Win2D pipeline, including render-target bindings
    // implicitly unbound when a texture becomes a compute shader input.
    com_ptr<ID3DDeviceContextState> previousState;c->SwapDeviceContextState(s.computeState.get(),previousState.put());
    UINT clear[4]{};c->ClearUnorderedAccessViewUint(s.output.get(),clear);
    UINT dimensions[36]={s.width,s.height,static_cast<UINT>(count),0};
    if(count)memcpy(dimensions+4,regions,count*16);
    c->UpdateSubresource(s.constants.get(),0,nullptr,dimensions,0,0);
    ID3D11ShaderResourceView* sources[]={s.first.get(),s.second.get()};auto uav=s.output.get();auto constants=s.constants.get();
    c->CSSetShader(s.shader.get(),nullptr,0);c->CSSetShaderResources(0,2,sources);c->CSSetUnorderedAccessViews(0,1,&uav,nullptr);c->CSSetConstantBuffers(0,1,&constants);
    c->Dispatch((s.width+7)/8,(s.height+7)/8,1);
    c->CopyResource(s.readback.get(),s.flag.get());c->End(s.done.get());c->Flush();
    c->SwapDeviceContextState(previousState.get(),nullptr);return S_OK;
}
extern "C" __declspec(dllexport) HRESULT __stdcall OmniPollDifference(void* handle,UINT* changed) noexcept {
    if(!handle||!changed)return E_INVALIDARG;auto& s=*static_cast<Difference*>(handle);
    DeviceLock lock(s.multithread.get());
    auto result=s.context->GetData(s.done.get(),nullptr,0,D3D11_ASYNC_GETDATA_DONOTFLUSH);if(result!=S_OK)return result;
    D3D11_MAPPED_SUBRESOURCE mapped{};result=s.context->Map(s.readback.get(),0,D3D11_MAP_READ,D3D11_MAP_FLAG_DO_NOT_WAIT,&mapped);
    if(result==DXGI_ERROR_WAS_STILL_DRAWING)return S_FALSE;if(FAILED(result))return result;
    *changed=*static_cast<UINT*>(mapped.pData);s.context->Unmap(s.readback.get(),0);return S_OK;
}
extern "C" __declspec(dllexport) void __stdcall OmniDestroyDifference(void* handle) noexcept {delete static_cast<Difference*>(handle);}
