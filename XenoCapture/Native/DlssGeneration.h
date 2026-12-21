// Included by XenoDlssBridge.cpp. The D3D12 queue only owns NGX frame generation.
// The D3D11 preview still owns timing, presentation and all capture resources.
#pragma once
namespace {
struct Handle {
    HANDLE value{};
    ~Handle() { if (value) CloseHandle(value); }
};
void CheckFg(HRESULT hr) { if (FAILED(hr)) throw unsigned(hr); }
void CheckFg(NVSDK_NGX_Result result) { if (NVSDK_NGX_FAILED(result)) throw unsigned(result); }

struct Generator {
    ComPtr<ID3D11DeviceContext4> source;
    ComPtr<ID3D11ComputeShader> prepare;
    ComPtr<ID3D11Texture2D> images[4];
    ComPtr<ID3D11UnorderedAccessView> views[3];
    ComPtr<ID3D11Fence> sync;
    ComPtr<ID3D12Device> gpu;
    ComPtr<ID3D12Fence> fence;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12Resource> resources[4];
    struct Slot {
        ComPtr<ID3D12CommandAllocator> allocator;
        ComPtr<ID3D12GraphicsCommandList> list;
        UINT64 done{};
    } ring[8];
    UINT cursor{}, w{}, h{}, maximum{};
    UINT64 serial{};
    std::wstring models, cache;
    const wchar_t* search[1]{};
    NVSDK_NGX_FeatureCommonInfo common{};
    NVSDK_NGX_Parameter* params{};
    NVSDK_NGX_Handle* feature{};
    bool initialized{};
    ~Generator() {
        if (feature) NVSDK_NGX_D3D12_ReleaseFeature(feature);
        if (params) NVSDK_NGX_D3D12_DestroyParameters(params);
        if (initialized) NVSDK_NGX_D3D12_Shutdown1(gpu.Get());
    }

    void Attach(ID3D11Device* input) {
        ComPtr<ID3D11Device5> device;
        CheckFg(input->QueryInterface(IID_PPV_ARGS(&device)));
        ComPtr<ID3D11DeviceContext> context;
        device->GetImmediateContext(&context);
        CheckFg(context.As(&source));
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        CheckFg(device.As(&dxgi));
        CheckFg(dxgi->GetAdapter(&adapter));
        CheckFg(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&gpu)));
        D3D12_COMMAND_QUEUE_DESC desc{};
        CheckFg(gpu->CreateCommandQueue(&desc, IID_PPV_ARGS(&queue)));
        CheckFg(gpu->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&fence)));
        Handle handle;
        CheckFg(gpu->CreateSharedHandle(fence.Get(), nullptr, GENERIC_ALL, nullptr, &handle.value));
        CheckFg(device->OpenSharedFence(handle.value, IID_PPV_ARGS(&sync)));
        CheckFg(device->CreateComputeShader(generationInputs, sizeof(generationInputs), nullptr, &prepare));
        DXGI_FORMAT formats[]{DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_FORMAT_R16G16_FLOAT,
            DXGI_FORMAT_R32_FLOAT, DXGI_FORMAT_R8G8B8A8_UNORM};
        for (int i = 0; i < 4; i++) {
            D3D11_TEXTURE2D_DESC t{};
            t.Width=w; t.Height=h;
            t.MipLevels=t.ArraySize=t.SampleDesc.Count=1;
            t.BindFlags=D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_SHADER_RESOURCE;
            t.MiscFlags=D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED;
            t.Format=formats[i];
            CheckFg(device->CreateTexture2D(&t, nullptr, &images[i]));
            if (i<3) CheckFg(device->CreateUnorderedAccessView(images[i].Get(), nullptr, &views[i]));
            ComPtr<IDXGIResource1> share;
            CheckFg(images[i].As(&share));
            Handle link;
            CheckFg(share->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &link.value));
            CheckFg(gpu->OpenSharedHandle(link.value, IID_PPV_ARGS(&resources[i])));
        }
    }
    void Await(UINT64 point) {
        if (fence->GetCompletedValue() >= point) return;
        Handle ready;
        ready.value=CreateEventW(nullptr,FALSE,FALSE,nullptr);
        if (!ready.value) throw unsigned(E_FAIL);
        CheckFg(fence->SetEventOnCompletion(point, ready.value));
        if (WaitForSingleObject(ready.value, 5000) != WAIT_OBJECT_0) throw unsigned(DXGI_ERROR_WAIT_TIMEOUT);
    }
    ID3D12GraphicsCommandList* Begin() {
        Slot& slot=ring[cursor];
        if (slot.list) {
            Await(slot.done);
            CheckFg(slot.allocator->Reset());
            CheckFg(slot.list->Reset(slot.allocator.Get(), nullptr));
        } else {
            CheckFg(gpu->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&slot.allocator)));
            CheckFg(gpu->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, slot.allocator.Get(), nullptr, IID_PPV_ARGS(&slot.list)));
        }
        return slot.list.Get();
    }
    void Submit() {
        Slot& slot=ring[cursor];
        CheckFg(slot.list->Close());
        ID3D12CommandList* cmd=slot.list.Get();
        queue->ExecuteCommandLists(1,&cmd);
        CheckFg(queue->Signal(fence.Get(), ++serial));
        slot.done=serial;
        cursor=(cursor+1)%_countof(ring);
    }
    void Initialize(const wchar_t* directory, const wchar_t* storage, UINT multiplier, bool lite) {
        models=directory; cache=storage;
        search[0]=models.c_str();
        common.PathListInfo={search,1};
        common.LoggingInfo.LoggingCallback=Quiet;
        common.LoggingInfo.MinimumLoggingLevel=NVSDK_NGX_LOGGING_LEVEL_OFF;
        common.LoggingInfo.DisableOtherLoggingSinks=true;
        CheckFg(NVSDK_NGX_D3D12_Init_with_ProjectID(Project, NVSDK_NGX_ENGINE_TYPE_CUSTOM, "1.0", cache.c_str(), gpu.Get(), &common));
        initialized=true;
        CheckFg(NVSDK_NGX_D3D12_GetCapabilityParameters(&params));
        int available=0, extra=0;
        params->Get(NVSDK_NGX_Parameter_FrameGeneration_Available,&available);
        params->Get(NVSDK_NGX_DLSSG_Parameter_MultiFrameCountMax,&extra);
        maximum=extra>0 ? UINT(extra)+1 : 2;
        if (!available || multiplier>maximum) throw unsigned(NVSDK_NGX_Result_FAIL_FeatureNotSupported);
        params->Set(NVSDK_NGX_DLSSG_Parameter_LiteCandidateBlendingEnabled, unsigned(lite));
        NVSDK_NGX_DLSSG_Create_Params config{w,h,DXGI_FORMAT_R8G8B8A8_UNORM,w,h,false};
        CheckFg(NGX_D3D12_CREATE_DLSSG(Begin(),1,1,&feature,params,&config));
        Submit();
        Await(serial);
    }
    void Inputs(ID3D11ShaderResourceView* image, ID3D11ShaderResourceView* motion) {
        ID3D11ShaderResourceView* inputs[]{image,motion};
        ID3D11UnorderedAccessView* outputs[]{views[0].Get(),views[1].Get(),views[2].Get()};
        source->CSSetShader(prepare.Get(),nullptr,0);
        source->CSSetShaderResources(0,2,inputs);
        source->CSSetUnorderedAccessViews(0,3,outputs,nullptr);
        source->Dispatch((w+15)/16,(h+7)/8,1);
        ID3D11ShaderResourceView* clearInputs[2]{};
        ID3D11UnorderedAccessView* clearOutputs[3]{};
        source->CSSetShaderResources(0,2,clearInputs);
        source->CSSetUnorderedAccessViews(0,3,clearOutputs,nullptr);
        source->CSSetShader(nullptr,nullptr,0);
    }
    void Evaluate(ID3D11ShaderResourceView* image, ID3D11ShaderResourceView* motion,
                  ID3D11Texture2D* target, UINT phase, UINT factor, bool reset) {
        if (!image || !phase || phase>=factor || factor>maximum) throw unsigned(E_INVALIDARG);
        if (phase==1) Inputs(image, motion);
        CheckFg(source->Signal(sync.Get(),++serial));
        source->Flush();
        CheckFg(queue->Wait(fence.Get(),serial));
        auto* list=Begin();
        D3D12_RESOURCE_BARRIER barriers[4]{};
        for (int i=0;i<4;i++) {
            barriers[i].Type=D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            barriers[i].Transition={resources[i].Get(),0,D3D12_RESOURCE_STATE_COMMON,
                i==3 ? D3D12_RESOURCE_STATE_UNORDERED_ACCESS : D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE};
        }
        list->ResourceBarrier(4,barriers);
        NVSDK_NGX_D3D12_DLSSG_Eval_Params input{};
        input.pBackbuffer=resources[0].Get();
        input.pMVecs=resources[1].Get();
        input.pDepth=resources[2].Get();
        input.pOutputInterpFrame=resources[3].Get();
        NVSDK_NGX_DLSSG_Opt_Eval_Params args{};
        args.multiFrameCount=factor-1;
        args.multiFrameIndex=phase;
        args.reset=reset;
        args.cameraMotionIncluded=true;
        args.motionVectorsInvalidValue=FLT_MAX;
        args.mvecScale[0]=args.mvecScale[1]=1;
        args.backbufferSubrectSize=args.depthSubrectSize=args.mvecsSubrectSize=args.outputInterpSubrectSize={w,h};
        // The capture has no camera metadata. All camera movement is carried
        // by the measured normalized field, with a fixed projection for depth.
        using namespace DirectX;
        args.cameraAspectRatio=float(w)/h;
        args.cameraNear=.1f; args.cameraFar=100.f; args.cameraFOV=XM_PIDIV2;
        args.cameraRight[0]=args.cameraUp[1]=args.cameraFwd[2]=1;
        auto projection=XMMatrixPerspectiveFovLH(args.cameraFOV,args.cameraAspectRatio,args.cameraNear,args.cameraFar);
        auto store=[](float (&dest)[4][4], FXMMATRIX matrix) {
            XMFLOAT4X4 values; XMStoreFloat4x4(&values,matrix); memcpy(dest,&values,sizeof(dest));
        };
        store(args.cameraViewToClip,projection);
        store(args.clipToCameraView,XMMatrixInverse(nullptr,projection));
        store(args.prevClipToClip,XMMatrixIdentity());
        store(args.clipToPrevClip,XMMatrixIdentity());
        store(args.clipToLensClip,XMMatrixIdentity());
        CheckFg(NGX_D3D12_EVALUATE_DLSSG(list,feature,params,&input,&args));
        for (auto& b : barriers) std::swap(b.Transition.StateBefore,b.Transition.StateAfter);
        list->ResourceBarrier(4,barriers);
        Submit();
        CheckFg(source->Wait(sync.Get(),serial));
        if (target) source->CopyResource(target,images[3].Get());
    }
};
}

extern "C" __declspec(dllexport) unsigned XenoFgCreate(ID3D11Device* device, const wchar_t* models, const wchar_t* cache,
        UINT w, UINT h, UINT factor, UINT lite, void** handle) noexcept {
    if (!device || !models || !cache || !handle || !w || !h || factor<2 || factor>6) return E_INVALIDARG;
    *handle=nullptr;
    try {
        std::lock_guard<std::mutex> lock(lifecycle);
        auto s=std::make_unique<Generator>();
        s->w=w; s->h=h;
        s->Attach(device);
        s->Initialize(models,cache,factor,lite!=0);
        *handle=s.release();
        return 0;
    } catch (unsigned error) { return error; } catch (...) { return E_FAIL; }
}
extern "C" __declspec(dllexport) unsigned XenoFgStep(Generator* s, ID3D11ShaderResourceView* image,
        ID3D11ShaderResourceView* motion, ID3D11Texture2D* output, UINT step, UINT factor, UINT reset) noexcept {
    if (!s) return E_INVALIDARG;
    try {
        std::lock_guard<std::mutex> lock(lifecycle);
        s->Evaluate(image,motion,output,step,factor,reset!=0);
        return 0;
    } catch (unsigned error) { return error; } catch (...) { return E_FAIL; }
}
extern "C" __declspec(dllexport) void XenoFgDestroy(Generator* s) noexcept {
    if (!s) return;
    try {
        std::lock_guard<std::mutex> lock(lifecycle);
        if (s->serial > 1) s->source->Flush();
        s->Await(s->serial);
        delete s;
    } catch (...) { gpuStalled=true; }
}
