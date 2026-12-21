// Direct3D 11 preview <-> DirectML. The shared textures and fence belong to
// one adapter. All packing, inference and unpacking stay on the GPU.
#define NOMINMAX
#include <windows.h>
#include <d3d11_4.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <dml_provider_factory.h>
#include <RifePack.h>
#include <RifeUnpack.h>
#include <memory>
#include <string>

namespace {
using Microsoft::WRL::ComPtr;
void Check(HRESULT hr) { if (FAILED(hr)) throw hr; }
struct SharedHandle {
    HANDLE value{};
    ~SharedHandle() { if (value) CloseHandle(value); }
};

struct Runtime {
    const OrtApi* ort{};
    const OrtDmlApi* dml{};
    OrtEnv* env{};
    decltype(&DMLCreateDevice) create{};
    void CheckOrt(OrtStatus* s) {
        if (!s) return;
        std::string message = ort->GetErrorMessage(s);
        ort->ReleaseStatus(s);
        throw message;
    }
    Runtime(HMODULE ml, HMODULE inference) {
        create = reinterpret_cast<decltype(create)>(GetProcAddress(ml, "DMLCreateDevice"));
        auto base = reinterpret_cast<decltype(&OrtGetApiBase)>(GetProcAddress(inference, "OrtGetApiBase"));
        if (!create || !base || !(ort = base()->GetApi(ORT_API_VERSION))) throw E_NOINTERFACE;
        CheckOrt(ort->CreateEnv(ORT_LOGGING_LEVEL_FATAL, "Xeno", &env));
        CheckOrt(ort->DisableTelemetryEvents(env));
        CheckOrt(ort->GetExecutionProviderApi("DML", ORT_API_VERSION, reinterpret_cast<const void**>(&dml)));
    }
    ~Runtime() { if (env) ort->ReleaseEnv(env); }
};

struct Tensor {
    ComPtr<ID3D12Resource> buffer;
    void* memory{};
    OrtValue* value{};
};
struct Session {
    Runtime& rt;
    const OrtApi* api;
    ComPtr<ID3D11DeviceContext4> preview;
    ComPtr<ID3D11Texture2D> shared[3];
    ComPtr<ID3D11Fence> sync;
    ComPtr<ID3D12Fence> fence;
    ComPtr<ID3D12Device> device;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<IDMLDevice> ml;
    ComPtr<ID3D12Resource> textures[3];
    ComPtr<ID3D12DescriptorHeap> descriptors;
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> pack, unpack;
    ComPtr<ID3D12CommandAllocator> commands;
    ComPtr<ID3D12GraphicsCommandList> before[2], after;
    UINT width{}, height{}, pitch{}, rows{}, factor{}, scale{};
    UINT64 serial{};
    Tensor input, output;
    OrtSessionOptions* options{};
    OrtSession* model{};
    OrtMemoryInfo* info{};
    OrtIoBinding* binding{};
    OrtRunOptions* run{};
    explicit Session(Runtime& r) : rt(r), api(r.ort) {}
    void Ort(OrtStatus* result) { rt.CheckOrt(result); }
    void Release(Tensor& t) {
        if (t.value) api->ReleaseValue(t.value);
        if (t.memory) if (auto* e = rt.dml->FreeGPUAllocation(t.memory)) api->ReleaseStatus(e);
    }
    ~Session() {
        if (binding) api->ReleaseIoBinding(binding);
        if (run) api->ReleaseRunOptions(run);
        Release(output); Release(input);
        if (info) api->ReleaseMemoryInfo(info);
        if (model) api->ReleaseSession(model);
        if (options) api->ReleaseSessionOptions(options);
    }
    bool Drain() {
        if (!queue || !fence) return true;
        if (serial != 0 && preview) preview->Flush();
        if (FAILED(queue->Signal(fence.Get(), ++serial))) return false;
        SharedHandle done;
        done.value = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        return done.value && SUCCEEDED(fence->SetEventOnCompletion(serial, done.value))
            && WaitForSingleObject(done.value, 5000) == WAIT_OBJECT_0;
    }
    void Connect(ID3D11Device* source) {
        ComPtr<ID3D11Device5> d;
        Check(source->QueryInterface(IID_PPV_ARGS(&d)));
        ComPtr<ID3D11DeviceContext> ctx;
        d->GetImmediateContext(&ctx);
        Check(ctx.As(&preview));
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        Check(d.As(&dxgi));
        Check(dxgi->GetAdapter(&adapter));
        Check(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device)));
        D3D12_COMMAND_QUEUE_DESC desc{};
        Check(device->CreateCommandQueue(&desc, IID_PPV_ARGS(&queue)));
        Check(rt.create(device.Get(), DML_CREATE_DEVICE_FLAG_NONE, IID_PPV_ARGS(&ml)));
        SharedHandle handle;
        Check(device->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&fence)));
        Check(device->CreateSharedHandle(fence.Get(), nullptr, GENERIC_ALL, nullptr, &handle.value));
        Check(d->OpenSharedFence(handle.value, IID_PPV_ARGS(&sync)));
        D3D12_DESCRIPTOR_HEAP_DESC heap{ D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, 3, D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE };
        Check(device->CreateDescriptorHeap(&heap, IID_PPV_ARGS(&descriptors)));
        auto cpu = descriptors->GetCPUDescriptorHandleForHeapStart();
        for (int i = 0; i < 3; ++i) {
            D3D11_TEXTURE2D_DESC t{};
            t.Width = i == 2 ? width / scale : width;
            t.Height = i == 2 ? height / scale : height;
            t.MipLevels = t.ArraySize = t.SampleDesc.Count = 1;
            t.Format = i < 2 ? DXGI_FORMAT_B8G8R8A8_UNORM : DXGI_FORMAT_R8G8B8A8_UNORM;
            t.BindFlags = D3D11_BIND_SHADER_RESOURCE | (i < 2 ? D3D11_BIND_RENDER_TARGET : D3D11_BIND_UNORDERED_ACCESS);
            t.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED;
            Check(d->CreateTexture2D(&t, nullptr, &shared[i]));
            ComPtr<IDXGIResource1> resource;
            Check(shared[i].As(&resource));
            SharedHandle link;
            Check(resource->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &link.value));
            Check(device->OpenSharedHandle(link.value, IID_PPV_ARGS(&textures[i])));
            if (i < 2) device->CreateShaderResourceView(textures[i].Get(), nullptr, cpu);
            else device->CreateUnorderedAccessView(textures[i].Get(), nullptr, nullptr, cpu);
            cpu.ptr += device->GetDescriptorHandleIncrementSize(heap.Type);
        }
    }
    void Allocate(Tensor& t, UINT channels) {
        D3D12_HEAP_PROPERTIES heap{ D3D12_HEAP_TYPE_DEFAULT };
        D3D12_RESOURCE_DESC desc{};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        desc.Width = UINT64(pitch) * rows * channels * sizeof(float);
        desc.Height = desc.DepthOrArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
        desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        Check(device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COMMON,
            nullptr, IID_PPV_ARGS(&t.buffer)));
        Ort(rt.dml->CreateGPUAllocationFromD3DResource(t.buffer.Get(), &t.memory));
        int64_t dims[]{1, channels, rows, pitch};
        Ort(api->CreateTensorWithDataAsOrtValue(info, t.memory, desc.Width, dims, 4,
            ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT, &t.value));
    }
    void Configure(const wchar_t* path) {
        Ort(api->CreateSessionOptions(&options));
        Ort(api->DisableMemPattern(options));
        Ort(api->SetSessionExecutionMode(options, ORT_SEQUENTIAL));
        Ort(api->SetIntraOpNumThreads(options, 1));
        Ort(api->SetSessionGraphOptimizationLevel(options, ORT_ENABLE_ALL));
        Ort(api->AddFreeDimensionOverrideByName(options, "batch", 1));
        Ort(api->AddFreeDimensionOverrideByName(options, "width", pitch));
        Ort(api->AddFreeDimensionOverrideByName(options, "height", rows));
        Ort(rt.dml->SessionOptionsAppendExecutionProvider_DML1(options, ml.Get(), queue.Get()));
        Ort(api->CreateSession(rt.env, path, options, &model));
        Ort(api->CreateMemoryInfo("DML", OrtDeviceAllocator, 0, OrtMemTypeDefault, &info));
        Allocate(input, 7); Allocate(output, 3);
        Ort(api->CreateIoBinding(model, &binding));
        Ort(api->BindInput(binding, "input", input.value));
        Ort(api->BindOutput(binding, "output", output.value));
        Ort(api->CreateRunOptions(&run));
        Ort(api->AddRunConfigEntry(run, "disable_synchronize_execution_providers", "1"));
    }
    void Build() {
        D3D12_DESCRIPTOR_RANGE ranges[] = { {D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 2, 0, 0, 0},
            {D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 1, 2, 0, 2} };
        D3D12_ROOT_PARAMETER p[4]{};
        p[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        p[0].DescriptorTable = {2, ranges};
        p[1].ParameterType = p[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
        p[2].Descriptor.ShaderRegister = 1;
        p[3].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        p[3].Constants = {0, 0, 6};
        D3D12_ROOT_SIGNATURE_DESC desc{4, p};
        ComPtr<ID3DBlob> blob;
        Check(D3D12SerializeRootSignature(&desc, D3D_ROOT_SIGNATURE_VERSION_1, &blob, nullptr));
        Check(device->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&root)));
        D3D12_COMPUTE_PIPELINE_STATE_DESC pipeline{};
        pipeline.pRootSignature = root.Get();
        pipeline.CS = {rifePack, sizeof(rifePack)};
        Check(device->CreateComputePipelineState(&pipeline, IID_PPV_ARGS(&pack)));
        pipeline.CS = {rifeUnpack, sizeof(rifeUnpack)};
        Check(device->CreateComputePipelineState(&pipeline, IID_PPV_ARGS(&unpack)));
        Check(device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&commands)));
        for (UINT n = 1; n < factor; n++) Record(&before[n-1], n);
        Record(&after, 0);
    }
    void Record(ID3D12GraphicsCommandList** destination, UINT step) {
        Check(device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, commands.Get(),
            step ? pack.Get() : unpack.Get(), IID_PPV_ARGS(destination)));
        auto cmd = *destination;
        cmd->SetComputeRootSignature(root.Get());
        cmd->SetDescriptorHeaps(1, descriptors.GetAddressOf());
        cmd->SetComputeRootDescriptorTable(0, descriptors->GetGPUDescriptorHandleForHeapStart());
        cmd->SetComputeRootUnorderedAccessView(1, input.buffer->GetGPUVirtualAddress());
        cmd->SetComputeRootUnorderedAccessView(2, output.buffer->GetGPUVirtualAddress());
        struct Layout { UINT w,h,pitch,plane; float phase; UINT scale; } data{width,height,pitch,pitch*rows*4,float(step)/factor,scale};
        cmd->SetComputeRoot32BitConstants(3, 6, &data, 0);
        cmd->Dispatch(pitch / 16, rows / 8, 1);
        Check(cmd->Close());
    }
    void Evaluate(ID3D11Texture2D* a, ID3D11Texture2D* b, ID3D11Texture2D* target, UINT step) {
        if (!step || step >= factor || !a || !b || !target) throw E_INVALIDARG;
        preview->CopyResource(shared[0].Get(), a);
        preview->CopyResource(shared[1].Get(), b);
        Check(preview->Signal(sync.Get(), ++serial));
        preview->Flush();
        Check(queue->Wait(fence.Get(), serial));
        ID3D12CommandList* encode = before[step-1].Get();
        queue->ExecuteCommandLists(1, &encode);
        Ort(api->RunWithBinding(model, run, binding));
        ID3D12CommandList* decode = after.Get();
        queue->ExecuteCommandLists(1, &decode);
        Check(queue->Signal(fence.Get(), ++serial));
        Check(preview->Wait(sync.Get(), serial));
        preview->CopyResource(target, shared[2].Get());
    }
};
}

extern "C" __declspec(dllexport) HRESULT XenoRifeCreateV2(ID3D11Device* d, HMODULE ml, HMODULE ort,
    const wchar_t* model, UINT w, UINT h, UINT factor, UINT scale, void** handle) noexcept {
    if (!d || !ml || !ort || !handle || !model || !w || !h || w > 4096 || h > 4096 ||
        UINT64(w) * h > 1920 * 1080 || factor < 2 || factor > 3 || !scale || scale>3 || w%scale || h%scale) return E_INVALIDARG;
    *handle = nullptr;
    try {
        static Runtime runtime(ml, ort);
        auto s = std::make_unique<Session>(runtime);
        s->width = w; s->height = h; s->factor = factor;
        s->scale = scale;
        s->pitch = (w / scale + 63) & ~63u; s->rows = (h / scale + 63) & ~63u;
        s->Connect(d);
        s->Configure(model);
        // Recorded commands contain the GPU addresses of the allocated tensors.
        s->Build();
        *handle = s.release();
        return S_OK;
    } catch (HRESULT error) { return error; }
    catch (...) { return E_FAIL; }
}
extern "C" __declspec(dllexport) HRESULT XenoRifeStep(Session* session, ID3D11Texture2D* a,
    ID3D11Texture2D* b, ID3D11Texture2D* output, UINT step) noexcept {
    if (!session) return E_INVALIDARG;
    try { session->Evaluate(a,b,output,step); return S_OK; }
    catch (HRESULT error) { return error; } catch (...) { return E_FAIL; }
}
extern "C" __declspec(dllexport) void XenoRifeDestroy(Session* session) noexcept {
    if (session && session->Drain()) delete session;
}
