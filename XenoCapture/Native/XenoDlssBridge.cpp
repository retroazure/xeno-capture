// Xeno Capture's optional DLSS Super Resolution bridge. NVIDIA SDK binaries and
// headers remain subject to the NVIDIA RTX SDKs license provided with the SDK.
#define NOMINMAX
#include <windows.h>
#include <d3d11_1.h>
#include <d3d11_4.h>
#include <d3d12.h>
#include <DirectXMath.h>
#include <d3d10.h>
#include <wrl/client.h>
#include <nvsdk_ngx_helpers_d3d.h>
#include <nvsdk_ngx_helpers_dlssg_d3d.h>
#include <GenerationInputs.h>
#include <DlssInputs.h>
#include <memory>
#include <mutex>
#include <string>
#include <chrono>

namespace {
using Microsoft::WRL::ComPtr;
using Clock = std::chrono::steady_clock;
constexpr char Project[] = "12f219b4-8256-45db-97c1-4e96c3cd541c";
std::mutex lifecycle;
bool gpuStalled = false;

void NVSDK_CONV Quiet(const char*, NVSDK_NGX_Logging_Level, NVSDK_NGX_Feature) {}

// Keep the renderer's bindings and cached pipeline state intact across NGX.
struct ScopedState {
    ID3D11DeviceContext1* context;
    ComPtr<ID3DDeviceContextState> previous;
    ScopedState(ID3D11DeviceContext1* ctx, ID3DDeviceContextState* state) : context(ctx) {
        if (context && state) context->SwapDeviceContextState(state, &previous);
        else context = nullptr;
    }
    ~ScopedState() {
        if (context) context->SwapDeviceContextState(previous.Get(), nullptr);
    }
};

struct Field {
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11UnorderedAccessView> uav;

    bool Allocate(ID3D11Device* device, UINT w, UINT h, DXGI_FORMAT format) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w;
        desc.Height = h;
        desc.Format = format;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.BindFlags = D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_SHADER_RESOURCE;
        return SUCCEEDED(device->CreateTexture2D(&desc, nullptr, &texture))
            && SUCCEEDED(device->CreateUnorderedAccessView(texture.Get(), nullptr, &uav));
    }
};

struct InputSettings { UINT width, height; float jitterX, jitterY; };
static_assert(sizeof(InputSettings) == 16);

// Device initialization does not use the immediate context. The caller can
// run it while continuing to display frames on the render thread.
struct Runtime {
    ComPtr<ID3D11Device> device;
    std::wstring models, cache;
    const wchar_t* search[1]{};
    NVSDK_NGX_FeatureCommonInfo common{};
    bool initialized = false;

    ~Runtime() {
        if (initialized) NVSDK_NGX_D3D11_Shutdown1(device.Get());
    }

    unsigned Open(ID3D11Device* input, const wchar_t* directory, const wchar_t* cacheDirectory) {
        device = input;
        models = directory;
        cache = cacheDirectory;
        search[0] = models.c_str();
        common.PathListInfo.Path = search;
        common.PathListInfo.Length = 1;
        common.LoggingInfo.LoggingCallback = Quiet;
        common.LoggingInfo.MinimumLoggingLevel = NVSDK_NGX_LOGGING_LEVEL_OFF;
        common.LoggingInfo.DisableOtherLoggingSinks = true;
        auto result = NVSDK_NGX_D3D11_Init_with_ProjectID(Project, NVSDK_NGX_ENGINE_TYPE_CUSTOM,
            "1.0", cache.c_str(), device.Get(), &common);
        initialized = NVSDK_NGX_SUCCEED(result);
        return result;
    }
};

struct Session {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext1> context;
    ComPtr<ID3DDeviceContextState> state;
    ComPtr<ID3D10Multithread> protection;
    BOOL priorProtection = FALSE;
    ComPtr<ID3D11Buffer> constants;
    ComPtr<ID3D11ComputeShader> prepare;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11Query> completion;
    Field color, motion, depth;
    ComPtr<ID3D11Texture2D> output;
    UINT width = 0, height = 0;
    Clock::time_point lastFrame;
    NVSDK_NGX_Parameter* parameters = nullptr;
    NVSDK_NGX_Handle* feature = nullptr;

    ~Session() {
        ScopedState isolated(context.Get(), state.Get());
        if (feature) NVSDK_NGX_D3D11_ReleaseFeature(feature);
        if (parameters) NVSDK_NGX_D3D11_DestroyParameters(parameters);
        if (protection) protection->SetMultithreadProtected(priorProtection);
    }

    bool Allocate(ID3D11Device* input, UINT w, UINT h) {
        width = w;
        height = h;
        device = input;
        ComPtr<ID3D11Device1> extended;
        if (FAILED(device.As(&extended))) return false;
        extended->GetImmediateContext1(&context);
        if (FAILED(context.As(&protection))) return false;
        priorProtection = protection->SetMultithreadProtected(TRUE);
        D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
        D3D_FEATURE_LEVEL selected;
        if (FAILED(extended->CreateDeviceContextState(0, levels, 2, D3D11_SDK_VERSION,
            __uuidof(ID3D11Device), &selected, &state))) return false;

        D3D11_BUFFER_DESC buffer{};
        buffer.ByteWidth = sizeof(InputSettings);
        buffer.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        D3D11_SAMPLER_DESC sample{};
        sample.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        sample.AddressU = sample.AddressV = sample.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sample.ComparisonFunc = D3D11_COMPARISON_NEVER;
        sample.MaxAnisotropy = 1;
        D3D11_QUERY_DESC query{ D3D11_QUERY_EVENT, 0 };
        return SUCCEEDED(device->CreateQuery(&query, &completion))
            && SUCCEEDED(device->CreateBuffer(&buffer, nullptr, &constants))
            && SUCCEEDED(device->CreateSamplerState(&sample, &sampler))
            && SUCCEEDED(device->CreateComputeShader(dlssInputs, sizeof(dlssInputs), nullptr, &prepare))
            && color.Allocate(input, w, h, DXGI_FORMAT_R16G16B16A16_FLOAT)
            && motion.Allocate(input, w, h, DXGI_FORMAT_R16G16_FLOAT)
            && depth.Allocate(input, w, h, DXGI_FORMAT_R32_FLOAT);
    }

    unsigned Start(UINT targetW, UINT targetH, UINT model, UINT quality) {
        ScopedState isolated(context.Get(), state.Get());
        auto result = NVSDK_NGX_D3D11_GetCapabilityParameters(&parameters);
        if (NVSDK_NGX_FAILED(result)) return result;
        int available = 0;
        parameters->Get(NVSDK_NGX_Parameter_SuperSampling_Available, &available);
        if (!available) return NVSDK_NGX_Result_FAIL_FeatureNotSupported;
        NVSDK_NGX_DLSS_Create_Params create{};
        create.Feature.InWidth = width;
        create.Feature.InHeight = height;
        create.Feature.InTargetWidth = targetW;
        create.Feature.InTargetHeight = targetH;
        // Request the selected network independently of the input/output ratio.
        constexpr unsigned models[] = { NVSDK_NGX_DLSS_Hint_Render_Preset_K,
            NVSDK_NGX_DLSS_Hint_Render_Preset_M, NVSDK_NGX_DLSS_Hint_Render_Preset_L };
        constexpr NVSDK_NGX_PerfQuality_Value modes[] = { NVSDK_NGX_PerfQuality_Value_MaxQuality,
            NVSDK_NGX_PerfQuality_Value_Balanced, NVSDK_NGX_PerfQuality_Value_MaxPerf,
            NVSDK_NGX_PerfQuality_Value_UltraPerformance };
        constexpr const char* hints[] = { NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Quality,
            NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Balanced, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Performance,
            NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_UltraPerformance, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_DLAA,
            NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_UltraQuality };
        if (model >= _countof(models) || quality >= _countof(modes)) return NVSDK_NGX_Result_FAIL_InvalidParameter;
        for (auto hint : hints) parameters->Set(hint, models[model]);
        create.Feature.InPerfQualityValue = width == targetW && height == targetH
            ? NVSDK_NGX_PerfQuality_Value_DLAA : modes[quality];
        // SDR color and unjittered motion in input pixels, with conventional depth.
        create.InFeatureCreateFlags = NVSDK_NGX_DLSS_Feature_Flags_MVLowRes
            | NVSDK_NGX_DLSS_Feature_Flags_AutoExposure;
        return NGX_D3D11_CREATE_DLSS_EXT(context.Get(), &feature, parameters, &create);
    }

    unsigned Evaluate(ID3D11ShaderResourceView* current, ID3D11ShaderResourceView* previous,
        ID3D11ShaderResourceView* flow, ID3D11ShaderResourceView* cost, ID3D11Texture2D* target, bool reset) {
        ScopedState isolated(context.Get(), state.Get());
        // Captures are already rasterized. A changing subpixel offset creates
        // artificial motion in text and thin geometry without new sample data.
        InputSettings settings{ width, height, 0, 0 };
        context->UpdateSubresource(constants.Get(), 0, nullptr, &settings, 0, 0);
        context->CSSetShader(prepare.Get(), nullptr, 0);
        context->CSSetConstantBuffers(0, 1, constants.GetAddressOf());
        context->CSSetSamplers(0, 1, sampler.GetAddressOf());
        ID3D11ShaderResourceView* inputs[]{ current, reset ? nullptr : previous,
            reset ? nullptr : flow, reset ? nullptr : cost };
        ID3D11UnorderedAccessView* outputs[]{ color.uav.Get(), motion.uav.Get(), depth.uav.Get() };
        context->CSSetShaderResources(0, 4, inputs);
        context->CSSetUnorderedAccessViews(0, 3, outputs, nullptr);
        context->Dispatch((width + 15) / 16, (height + 7) / 8, 1);
        ID3D11UnorderedAccessView* unbound[3]{};
        ID3D11ShaderResourceView* empty[4]{};
        context->CSSetUnorderedAccessViews(0, 3, unbound, nullptr);
        context->CSSetShaderResources(0, 4, empty);

        output = target;
        NVSDK_NGX_D3D11_DLSS_Eval_Params eval{};
        eval.Feature.pInColor = color.texture.Get();
        eval.Feature.pInOutput = target;
        eval.pInDepth = depth.texture.Get();
        eval.pInMotionVectors = motion.texture.Get();
        eval.InMVScaleX = eval.InMVScaleY = 1.0f;
        eval.InPreExposure = eval.InExposureScale = 1.0f;
        eval.InJitterOffsetX = settings.jitterX;
        eval.InJitterOffsetY = settings.jitterY;
        eval.InRenderSubrectDimensions = { width, height };
        eval.InReset = reset;
        auto now = Clock::now();
        eval.InFrameTimeDeltaInMsec = reset ? 16.67f : std::chrono::duration<float, std::milli>(now - lastFrame).count();
        lastFrame = now;
        return NGX_D3D11_EVALUATE_DLSS_EXT(context.Get(), feature, parameters, &eval);
    }

    // Only teardown waits. Never fence the GPU in the live evaluation path.
    bool Finished() {
        if (FAILED(device->GetDeviceRemovedReason())) return true;
        context->End(completion.Get());
        context->Flush();
        auto deadline = Clock::now() + std::chrono::seconds(5);
        do {
            BOOL ready = FALSE;
            auto hr = context->GetData(completion.Get(), &ready, sizeof(ready), D3D11_ASYNC_GETDATA_DONOTFLUSH);
            if (hr == S_OK && ready) return true;
            if (FAILED(hr)) break;
            Sleep(1);
        } while (Clock::now() < deadline);
        return FAILED(device->GetDeviceRemovedReason());
    }
};
}

extern "C" __declspec(dllexport) unsigned XenoDlssOpen(ID3D11Device* device, const wchar_t* directory,
    const wchar_t* cache, Runtime** handle) noexcept {
    if (!device || !directory || !cache || !handle) return NVSDK_NGX_Result_FAIL_InvalidParameter;
    *handle = nullptr;
    try {
        std::lock_guard<std::mutex> lock(lifecycle);
        if (gpuStalled) return NVSDK_NGX_Result_Fail;
        auto runtime = std::make_unique<Runtime>();
        unsigned result = runtime->Open(device, directory, cache);
        if (result == NVSDK_NGX_Result_Success) *handle = runtime.release();
        return result;
    } catch (...) { return NVSDK_NGX_Result_Fail; }
}

extern "C" __declspec(dllexport) void XenoDlssClose(Runtime* runtime) noexcept {
    try {
        std::lock_guard<std::mutex> lock(lifecycle);
        if (!gpuStalled) delete runtime;
    } catch (...) {}
}

extern "C" __declspec(dllexport) unsigned XenoDlssCreateV3(Runtime* runtime,
    UINT w, UINT h, UINT tw, UINT th, UINT model, UINT quality, void** handle) noexcept {
    if (!runtime || !handle || !w || !h || tw < w || th < h)
        return NVSDK_NGX_Result_FAIL_InvalidParameter;
    *handle = nullptr;
    try {
        std::lock_guard<std::mutex> lock(lifecycle);
        if (gpuStalled) return NVSDK_NGX_Result_Fail;
        auto session = std::make_unique<Session>();
        if (!session->Allocate(runtime->device.Get(), w, h)) return NVSDK_NGX_Result_FAIL_UnableToInitializeFeature;
        unsigned result = session->Start(tw, th, model, quality);
        if (result == NVSDK_NGX_Result_Success) *handle = session.release();
        return result;
    } catch (...) { return NVSDK_NGX_Result_Fail; }
}

extern "C" __declspec(dllexport) unsigned XenoDlssEvaluate(void* handle, ID3D11ShaderResourceView* current,
    ID3D11ShaderResourceView* previous, ID3D11ShaderResourceView* motion, ID3D11ShaderResourceView* cost,
    ID3D11Texture2D* output, int reset) noexcept {
    // Both views are null for the explicit zero-vector mode. D3D11 returns
    // zeros for unbound inputs without resetting the temporal history.
    if (!handle || !current || !previous || (!motion != !cost) || !output)
        return NVSDK_NGX_Result_FAIL_InvalidParameter;
    try {
        std::lock_guard<std::mutex> lock(lifecycle);
        if (gpuStalled) return NVSDK_NGX_Result_Fail;
        return static_cast<Session*>(handle)->Evaluate(current, previous, motion, cost, output, reset != 0);
    } catch (...) { return NVSDK_NGX_Result_Fail; }
}

extern "C" __declspec(dllexport) void XenoDlssDestroy(void* handle) noexcept {
    if (!handle) return;
    try {
        std::lock_guard<std::mutex> lock(lifecycle);
        auto session = static_cast<Session*>(handle);
        if (session->Finished()) delete session;
        else gpuStalled = true; // Keep in-flight feature memory alive and refuse further sessions.
    } catch (...) {}
}

#include "DlssGeneration.h"
