// Xeno's Direct3D 11 / CUDA interop for NVIDIA Video Effects. The host
// supplies verified, already loaded runtime modules. No CUDA toolkit needed.
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <memory>

namespace {
using Microsoft::WRL::ComPtr;
using Ptr = void*;
struct Failure { int stage, status; };
void Check(int stage, int status) {
    if (status != 0) throw Failure{stage,status};
}
template<class F> F Bind(HMODULE module, const char* symbol) {
    auto entry = GetProcAddress(module, symbol);
    if (!entry) throw Failure{1, ERROR_PROC_NOT_FOUND};
    return reinterpret_cast<F>(entry);
}

// Public x64 CUDA runtime, NvCVImage and NvVFX function signatures.
struct Api {
    HMODULE cuda, cv, vfx;
    int (*adapter)(int*,IDXGIAdapter*);
    int (*select)(int);
    int (*streamNew)(Ptr*,unsigned);
    int (*streamWait)(Ptr);
    int (*streamDelete)(Ptr);
    int (*allocate)(Ptr*,size_t*,size_t,size_t);
    int (*release)(Ptr);
    int (*attach)(Ptr*,ID3D11Resource*,unsigned);
    int (*detach)(Ptr);
    int (*map)(int,Ptr*,Ptr);
    int (*unmap)(int,Ptr*,Ptr);
    int (*array)(Ptr*,Ptr,unsigned,unsigned);
    int (*read)(Ptr,size_t,Ptr,size_t,size_t,size_t,size_t,int,Ptr);
    int (*write)(Ptr,size_t,size_t,const void*,size_t,size_t,size_t,int,Ptr);
    int (*format)(DXGI_FORMAT,int*,int*,unsigned char*);
    int (*createImage)(unsigned,unsigned,int,int,unsigned,unsigned,unsigned,Ptr*);
    void (*clearImage)(Ptr);
    void (*destroyImage)(Ptr);
    int (*wrap)(Ptr,unsigned,unsigned,int,Ptr,int,int,unsigned,unsigned);
    int (*create)(const char*,Ptr*);
    void (*destroy)(Ptr);
    int (*image)(Ptr,const char*,Ptr);
    int (*number)(Ptr,const char*,unsigned);
    int (*stream)(Ptr,const char*,Ptr);
    int (*load)(Ptr);
    int (*run)(Ptr,int);

    Api(HMODULE c, HMODULE i, HMODULE e) : cuda(c), cv(i), vfx(e) {
#define GET(lib,member,symbol) member = Bind<decltype(member)>(lib,#symbol)
        GET(cuda,adapter,cudaD3D11GetDevice);
        GET(cuda,select,cudaSetDevice);
        GET(cuda,streamNew,cudaStreamCreateWithFlags);
        GET(cuda,streamWait,cudaStreamSynchronize);
        GET(cuda,streamDelete,cudaStreamDestroy);
        GET(cuda,allocate,cudaMallocPitch);
        GET(cuda,release,cudaFree);
        GET(cuda,attach,cudaGraphicsD3D11RegisterResource);
        GET(cuda,detach,cudaGraphicsUnregisterResource);
        GET(cuda,map,cudaGraphicsMapResources);
        GET(cuda,unmap,cudaGraphicsUnmapResources);
        GET(cuda,array,cudaGraphicsSubResourceGetMappedArray);
        GET(cuda,read,cudaMemcpy2DFromArrayAsync);
        GET(cuda,write,cudaMemcpy2DToArrayAsync);
        GET(cv,format,NvCVImage_FromD3DFormat);
        GET(cv,createImage,NvCVImage_Create);
        GET(cv,clearImage,NvCVImage_Dealloc);
        GET(cv,destroyImage,NvCVImage_Destroy);
        GET(cv,wrap,NvCVImage_Init);
        GET(vfx,create,NvVFX_CreateEffect);
        GET(vfx,destroy,NvVFX_DestroyEffect);
        GET(vfx,image,NvVFX_SetImage);
        GET(vfx,number,NvVFX_SetU32);
        GET(vfx,stream,NvVFX_SetCudaStream);
        GET(vfx,load,NvVFX_Load);
        GET(vfx,run,NvVFX_Run);
#undef GET
    }
};

struct Session {
    Api api;
    int ordinal = -1;
    unsigned width, height;
    Ptr stream{};
    struct Picture { Ptr pixels{}, image{}; size_t pitch{}; } pictures[3];
    struct Effect { Ptr handle{}; unsigned count{}; } effects[3];
    Ptr resources[3]{};
    unsigned long long revision{};
    Session(HMODULE c, HMODULE i, HMODULE e, unsigned w, unsigned h) :
        api(c,i,e), width(w), height(h) {}
    ~Session() {
        if (!stream || api.select(ordinal)) return;
        api.streamWait(stream);
        for (auto& e : effects) if (e.handle) api.destroy(e.handle);
        for (Ptr r : resources) if (r) api.detach(r);
        for (auto& p : pictures) {
            if (p.image) api.destroyImage(p.image);
            if (p.pixels) api.release(p.pixels);
        }
        api.streamDelete(stream);
    }

    void OpenStream(ID3D11Device* device, unsigned flags) {
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        Check(2,device->QueryInterface(IID_PPV_ARGS(&dxgi)));
        Check(2,dxgi->GetAdapter(&adapter));
        Check(3,api.adapter(&ordinal,adapter.Get()));
        Check(4,api.select(ordinal));
        Check(5,api.streamNew(&stream,flags));
    }

    void Initialize(ID3D11Device* device, unsigned mask) {
        OpenStream(device,1);
        int format{}, type{};
        unsigned char layout{};
        Check(6,api.format(DXGI_FORMAT_B8G8R8A8_UNORM,&format,&type,&layout));
        for (auto& p : pictures) {
            Check(7,api.allocate(&p.pixels,&p.pitch,width*4,height));
            Check(8,api.createImage(1,1,format,type,layout,0,1,&p.image));
            api.clearImage(p.image);
            Check(9,api.wrap(p.image,width,height,int(p.pitch),p.pixels,format,type,layout,1));
        }
        for (unsigned mode=0; mode<3; ++mode) {
            if (!(mask & (1u<<mode))) continue;
            auto& handle = effects[mode].handle;
            Check(10,api.create("VideoFrameGeneration",&handle));
            Check(11,api.stream(handle,"CudaStream",stream));
            Check(12,api.number(handle,"InputWidth",width));
            Check(13,api.number(handle,"InputHeight",height));
            Check(14,api.number(handle,"Mode",mode));
            // Xeno rejects cuts before submitting a pair.
            Check(15,api.number(handle,"AutomaticShotChangeDetectionEnabled",0));
            Check(16,api.image(handle,"SrcImage0",pictures[0].image));
            Check(17,api.image(handle,"SrcImage1",pictures[1].image));
            Check(18,api.load(handle));
            Check(19,api.image(handle,"DstImage0",pictures[2].image));
            Check(20,api.number(handle,"ShotChange",0));
        }
    }

    unsigned outputWidth{}, outputHeight{};
    ComPtr<ID3D11Texture2D> srTextures[2];
    void InitializeSr(ID3D11Device* device, ID3D11Texture2D* input, ID3D11Texture2D* output, unsigned quality) {
        // VideoSuperRes also queues work on the legacy CUDA stream.
        OpenStream(device,0);
        int format{}, type{};
        unsigned char layout{};
        Check(6,api.format(DXGI_FORMAT_R8G8B8A8_UNORM,&format,&type,&layout));
        for (int i=0;i<2;++i) {
            auto texture = i ? output : input;
            D3D11_TEXTURE2D_DESC desc{};
            texture->GetDesc(&desc);
            unsigned w=desc.Width,h=desc.Height;
            if (!w || !h || w>8192 || h>8192 || desc.Format!=DXGI_FORMAT_R8G8B8A8_UNORM)
                throw Failure{7,E_INVALIDARG};
            if (i) { outputWidth=w; outputHeight=h; }
            else { width=w; height=h; }
            auto& p=pictures[i];
            Check(8,api.allocate(&p.pixels,&p.pitch,w*4,h));
            Check(9,api.createImage(1,1,format,type,layout,0,1,&p.image));
            api.clearImage(p.image);
            Check(10,api.wrap(p.image,w,h,int(p.pitch),p.pixels,format,type,layout,1));
            srTextures[i]=texture;
        }
        if (quality<16 && (width!=outputWidth || height!=outputHeight)) throw Failure{12,E_INVALIDARG};
        auto& handle=effects[0].handle;
        Check(13,api.create("VideoSuperRes",&handle));
        Check(14,api.image(handle,"SrcImage0",pictures[0].image));
        Check(15,api.image(handle,"DstImage0",pictures[1].image));
        Check(16,api.stream(handle,"CudaStream",stream));
        Check(17,api.number(handle,"QualityLevel",quality));
        Check(18,api.load(handle));
    }

    void Upscale() {
        Check(19,api.select(ordinal));
        // The worker prepares the model. Only register with D3D on the render thread.
        if (!resources[0]) {
            Check(11,api.attach(&resources[0],srTextures[0].Get(),0));
            Check(11,api.attach(&resources[1],srTextures[1].Get(),0));
        }
        Check(20,api.map(2,resources,stream));
        try {
            Ptr in{},out{};
            constexpr int deviceCopy=3;
            Check(21,api.array(&in,resources[0],0,0));
            Check(22,api.array(&out,resources[1],0,0));
            auto& a=pictures[0];
            auto& b=pictures[1];
            Check(23,api.read(a.pixels,a.pitch,in,0,0,width*4,height,deviceCopy,stream));
            Check(24,api.run(effects[0].handle,1));
            Check(25,api.write(out,0,0,b.pixels,b.pitch,outputWidth*4,outputHeight,deviceCopy,stream));
        } catch (...) {
            api.unmap(2,resources,stream);
            throw;
        }
        Check(26,api.unmap(2,resources,stream));
    }

    void Render(ID3D11Texture2D* const* textures, unsigned earlier, unsigned mode,
                unsigned phase, unsigned count, unsigned long long pair) {
        auto& e=effects[mode];
        if (!e.handle) throw Failure{21,E_INVALIDARG};
        Check(22,api.select(ordinal));
        if (!resources[0]) {
            for (int i=0;i<3;i++) {
                D3D11_TEXTURE2D_DESC desc{};
                textures[i]->GetDesc(&desc);
                if (desc.Width!=width || desc.Height!=height || desc.Format!=DXGI_FORMAT_B8G8R8A8_UNORM)
                    throw Failure{23,E_INVALIDARG};
                Check(24,api.attach(&resources[i],textures[i],0));
            }
        }
        // Keep the input images on CUDA for all remaining phases of this pair.
        // Map/unmap orders the copies against the D3D11 presentation queue.
        bool fresh = revision!=pair;
        Ptr* mappedResources = fresh ? resources : resources+2;
        int n = fresh ? 3 : 1;
        Check(25,api.map(n,mappedResources,stream));
        constexpr int deviceCopy = 3;
        try {
            Ptr array{};
            if (fresh) {
                for (int i=0;i<2;++i) {
                    Check(26,api.array(&array,resources[earlier^i],0,0));
                    auto& p = pictures[i];
                    Check(27,api.read(p.pixels,p.pitch,array,0,0,width*4,height,deviceCopy,stream));
                }
                revision=pair;
            }
            if (e.count!=count) {
                Check(28,api.number(e.handle,"FrameMultiplier",count));
                e.count=count;
            }
            Check(29,api.number(e.handle,"FrameIndex",phase));
            Check(30,api.run(e.handle,1));
            Check(31,api.array(&array,resources[2],0,0));
            auto& out=pictures[2];
            Check(32,api.write(array,0,0,out.pixels,out.pitch,width*4,height,deviceCopy,stream));
        } catch (...) {
            api.unmap(n,mappedResources,stream);
            throw;
        }
        Check(33,api.unmap(n,mappedResources,stream));
    }
};
}

extern "C" __declspec(dllexport) int XenoVfgCreate(ID3D11Device* device, HMODULE cuda, HMODULE cv, HMODULE vfx,
    unsigned width, unsigned height, unsigned mask, Session** result, int* status) noexcept {
    if (!device || !cuda || !cv || !vfx || !result || !status || !width || !height ||
        width>4096 || height>4096 || UINT64(width)*height>1920*1080 || !mask || mask>7) return -1;
    *result=nullptr;
    try {
        auto session=std::make_unique<Session>(cuda,cv,vfx,width,height);
        session->Initialize(device,mask);
        *result=session.release();
        return 0;
    } catch (Failure f) { *status=f.status; return f.stage; }
    catch (...) { return -2; }
}
extern "C" __declspec(dllexport) int XenoVfgRender(Session* session, ID3D11Texture2D* a, ID3D11Texture2D* b,
    ID3D11Texture2D* output, unsigned earlier, unsigned mode, unsigned step, unsigned factor,
    unsigned long long pair, int* status) noexcept {
    if (!session || !status || !a || !b || !output || earlier>1 || mode>2 || factor<2 || factor>8 ||
        !step || step>=factor || !pair) return -1;
    try {
        ID3D11Texture2D* textures[]{a,b,output};
        session->Render(textures,earlier,mode,step,factor,pair);
        return 0;
    } catch (Failure f) { *status=f.status; return f.stage; }
    catch (...) { return -2; }
}
extern "C" __declspec(dllexport) void XenoVfgDestroy(Session* session) noexcept { delete session; }

extern "C" __declspec(dllexport) int XenoSrCreate(ID3D11Device* device, HMODULE cuda, HMODULE cv, HMODULE vfx,
    ID3D11Texture2D* input, ID3D11Texture2D* output, unsigned quality, Session** result, int* status) noexcept {
    if (!device || !cuda || !cv || !vfx || !input || !output || !result || !status ||
        !((quality>=8 && quality<=19) || quality==21 || quality==23)) return -1;
    *result=nullptr;
    try {
        auto s=std::make_unique<Session>(cuda,cv,vfx,0,0);
        s->InitializeSr(device,input,output,quality);
        *result=s.release();
        return 0;
    } catch (Failure f) { *status=f.status; return f.stage; }
    catch (...) { return -2; }
}

extern "C" __declspec(dllexport) int XenoSrRender(Session* session, int* status) noexcept {
    if (!session || !status || !session->outputWidth) return -1;
    try { session->Upscale(); return 0; }
    catch (Failure f) { *status=f.status; return f.stage; }
    catch (...) { return -2; }
}
