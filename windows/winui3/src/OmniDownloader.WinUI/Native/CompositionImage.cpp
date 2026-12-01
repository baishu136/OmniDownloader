// Public Win2D/D2D/WUC interop for a one-shot application-owned logo surface.
// No swap chain, device creation, screen input or rendering loop.
#include <windows.h>
#include <wincodec.h>
#include <d2d1_1.h>
#include <d2d1_1helper.h>
#include <windows.ui.composition.interop.h>
#include <winrt/Windows.UI.Composition.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <Microsoft.Graphics.Canvas.native.h>

extern "C" __declspec(dllexport) HRESULT __stdcall OmniCreateCompositionImage(
    IInspectable* compositorObject, IInspectable* canvasDeviceObject,
    wchar_t const* filename, int size, IInspectable** result, IInspectable** graphicsResult) noexcept
{
    if (!compositorObject || !canvasDeviceObject || !filename || !result || !graphicsResult || size < 1 || size > 2048) return E_INVALIDARG;
    *result = nullptr;
    *graphicsResult = nullptr;
    try
    {
        using namespace winrt;
        using namespace Windows::UI::Composition;
        using namespace Windows::Graphics::DirectX;
        Compositor compositor{ nullptr }; copy_from_abi(compositor, compositorObject);
        com_ptr<ABI::Microsoft::Graphics::Canvas::ICanvasResourceWrapperNative> wrapper;
        check_hresult(canvasDeviceObject->QueryInterface(wrapper.put()));
        com_ptr<ID2D1Device> device;
        check_hresult(wrapper->GetNativeResource(nullptr, 96, IID_PPV_ARGS(device.put())));
        CompositionGraphicsDevice graphics{ nullptr };
        auto interop = compositor.as<ABI::Windows::UI::Composition::ICompositorInterop>();
        check_hresult(interop->CreateGraphicsDevice(device.get(), reinterpret_cast<ABI::Windows::UI::Composition::ICompositionGraphicsDevice**>(put_abi(graphics))));
        auto surface = graphics.CreateDrawingSurface({ static_cast<float>(size), static_cast<float>(size) }, DirectXPixelFormat::B8G8R8A8UIntNormalized, DirectXAlphaMode::Premultiplied);
        auto drawing = surface.as<ABI::Windows::UI::Composition::ICompositionDrawingSurfaceInterop>();
        com_ptr<ID2D1DeviceContext> context; POINT offset{};
        check_hresult(drawing->BeginDraw(nullptr, IID_PPV_ARGS(context.put()), &offset));
        try
        {
            com_ptr<IWICImagingFactory> wic;
            check_hresult(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(wic.put())));
            com_ptr<IWICBitmapDecoder> decoder;
            check_hresult(wic->CreateDecoderFromFilename(filename, nullptr, GENERIC_READ, WICDecodeMetadataCacheOnLoad, decoder.put()));
            com_ptr<IWICBitmapFrameDecode> frame; check_hresult(decoder->GetFrame(0, frame.put()));
            com_ptr<IWICFormatConverter> converted; check_hresult(wic->CreateFormatConverter(converted.put()));
            check_hresult(converted->Initialize(frame.get(), GUID_WICPixelFormat32bppPBGRA, WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeCustom));
            com_ptr<ID2D1Bitmap> bitmap; check_hresult(context->CreateBitmapFromWicBitmap(converted.get(), nullptr, bitmap.put()));
            context->SetTransform(D2D1::Matrix3x2F::Translation(static_cast<float>(offset.x), static_cast<float>(offset.y)));
            context->Clear(D2D1::ColorF(0, 0));
            context->DrawBitmap(bitmap.get(), D2D1::RectF(0, 0, static_cast<float>(size), static_cast<float>(size)));
        }
        catch (...) { drawing->EndDraw(); throw; }
        check_hresult(drawing->EndDraw());
        *result = reinterpret_cast<IInspectable*>(detach_abi(surface));
        *graphicsResult = reinterpret_cast<IInspectable*>(detach_abi(graphics));
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}
