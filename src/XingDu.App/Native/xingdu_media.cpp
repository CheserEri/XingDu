// XingDu Windows native media engine (self-written)
// - DXGI Desktop Duplication capture
// - Media Foundation H.264/HEVC hardware (async MFT) & software encoder
// - Media Foundation H.264/HEVC decoder (NV12 -> BGRA)
// - GDI window capture fallback

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfobjects.h>
#include <mftransform.h>
#include <mferror.h>
#include <strmif.h>
#include <codecapi.h>
#include <initguid.h>
#include <vector>
#include <algorithm>
#include <string>
#include <stdio.h>
#include <cstdint>
#include <cmath>
#include <d3d10.h>
#include <d3d9.h>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mf.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")
#pragma comment(lib, "strmiids.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "d3d9.lib")

#define XD_API extern "C" __declspec(dllexport)

static INIT_ONCE g_mfOnce = INIT_ONCE_STATIC_INIT;
static volatile LONG g_convertMode = 1;

static BOOL CALLBACK InitMfOnce(PINIT_ONCE, PVOID, PVOID*) {
    MFStartup(MF_VERSION);
    return TRUE;
}
static void EnsureMfStarted() {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    InitOnceExecuteOnce(&g_mfOnce, InitMfOnce, nullptr, nullptr);
}

static inline void SafeRelease(IUnknown*& p) { if (p) { p->Release(); p = nullptr; } }
template <typename T> static inline void SafeReleaseT(T*& p) { if (p) { p->Release(); p = nullptr; } }

static const char* GetMftName(IMFActivate* act) {
    static char buf[256];
    buf[0] = 0;
    WCHAR wname[256] = {0}; UINT32 n = 0;
    IMFAttributes* a = nullptr;
    if (SUCCEEDED(act->QueryInterface(IID_PPV_ARGS(&a))) && a) {
        if (SUCCEEDED(a->GetString(MFT_FRIENDLY_NAME_Attribute, wname, 256, &n))) {
            WideCharToMultiByte(CP_UTF8, 0, wname, -1, buf, sizeof(buf), nullptr, nullptr);
        }
        a->Release();
    }
    return buf;
}

static std::string GetMftNameStr(IMFActivate* act) {
    WCHAR wname[256] = {0}; UINT32 n = 0;
    IMFAttributes* a = nullptr;
    std::string out;
    if (SUCCEEDED(act->QueryInterface(IID_PPV_ARGS(&a))) && a) {
        if (SUCCEEDED(a->GetString(MFT_FRIENDLY_NAME_Attribute, wname, 256, &n))) {
            char buf[512]; buf[0] = 0;
            WideCharToMultiByte(CP_UTF8, 0, wname, -1, buf, sizeof(buf), nullptr, nullptr);
            out = buf;
        }
        a->Release();
    }
    return out;
}

static bool IsKeyframeStream(const uint8_t* data, size_t len, byte codec) {
    size_t i = 0;
    while (i + 3 < len) {
        // find 00 00 01
        if (data[i] == 0 && data[i+1] == 0 && data[i+2] == 1) {
            size_t nalPos = i + 3;
            if (nalPos < len) {
                uint8_t b = data[nalPos];
                if (codec == 2) {
                    int t = (b >> 1) & 0x3F;
                    if (t >= 16 && t <= 21) return true;
                } else {
                    int t = b & 0x1F;
                    if (t == 5) return true;
                }
            }
            i = nalPos;
        } else {
            i++;
        }
    }
    return false;
}

static IMFSample* CreateSampleFromBuffer(const uint8_t* data, size_t len, LONGLONG sampleTime100ns, LONGLONG duration100ns) {
    if (!data || len == 0) return nullptr;
    IMFMediaBuffer* buffer = nullptr;
    if (FAILED(MFCreateMemoryBuffer((DWORD)len, &buffer)) || !buffer) return nullptr;
    BYTE* dst = nullptr;
    if (FAILED(buffer->Lock(&dst, nullptr, nullptr))) { buffer->Release(); return nullptr; }
    memcpy(dst, data, len);
    buffer->Unlock();
    buffer->SetCurrentLength((DWORD)len);
    IMFSample* sample = nullptr;
    if (FAILED(MFCreateSample(&sample)) || !sample) { buffer->Release(); return nullptr; }
    sample->AddBuffer(buffer);
    buffer->Release();
    sample->SetSampleTime(sampleTime100ns);
    sample->SetSampleDuration(duration100ns);
    return sample;
}

static bool CopySampleBytes(IMFSample* sample, std::vector<uint8_t>& out) {
    out.clear();
    if (!sample) return false;
    IMFMediaBuffer* mb = nullptr;
    if (FAILED(sample->ConvertToContiguousBuffer(&mb)) || !mb) return false;
    BYTE* p = nullptr; DWORD len = 0;
    HRESULT hr = mb->Lock(&p, nullptr, &len);
    if (FAILED(hr)) { mb->Release(); return false; }
    if (len > 0 && p) out.assign(p, p + len);
    mb->Unlock();
    mb->Release();
    return !out.empty();
}

static void SetCodecApiU32(IMFTransform* mft, REFGUID api, ULONG value) {
    ICodecAPI* ca = nullptr;
    if (SUCCEEDED(mft->QueryInterface(IID_PPV_ARGS(&ca))) && ca) {
        VARIANT v; VariantInit(&v); v.vt = VT_UI4; v.ulVal = value;
        ca->SetValue(&api, &v);
        ca->Release();
    }
}
static void SetCodecApiBool(IMFTransform* mft, REFGUID api, bool value) {
    ICodecAPI* ca = nullptr;
    if (SUCCEEDED(mft->QueryInterface(IID_PPV_ARGS(&ca))) && ca) {
        VARIANT v; VariantInit(&v); v.vt = VT_BOOL; v.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE;
        ca->SetValue(&api, &v);
        ca->Release();
    }
}

// ============================================================================
// Color conversion BGRA <-> NV12
// ============================================================================

static void BgraToNv12(const uint8_t* bgra, int stride, int w, int h, uint8_t* nv12) {
    uint8_t* yPlane = nv12;
    uint8_t* uvPlane = nv12 + (size_t)w * h;
    for (int y = 0; y < h; y += 2) {
        const uint8_t* row0 = bgra + (size_t)y * stride;
        const uint8_t* row1 = bgra + (size_t)(y + 1 < h ? y + 1 : y) * stride;
        uint8_t* yrow0 = yPlane + (size_t)y * w;
        uint8_t* yrow1 = yPlane + (size_t)(y + 1 < h ? y + 1 : y) * w;
        uint8_t* uv = uvPlane + (size_t)(y / 2) * (w / 2) * 2;
        for (int x = 0; x < w; x += 2) {
            const uint8_t* p00 = row0 + (size_t)x * 4;
            const uint8_t* p01 = row0 + (size_t)(x + 1 < w ? x + 1 : x) * 4;
            const uint8_t* p10 = row1 + (size_t)x * 4;
            const uint8_t* p11 = row1 + (size_t)(x + 1 < w ? x + 1 : x) * 4;
            int b0 = p00[0], g0 = p00[1], r0 = p00[2];
            int b1 = p01[0], g1 = p01[1], r1 = p01[2];
            int b2 = p10[0], g2 = p10[1], r2 = p10[2];
            int b3 = p11[0], g3 = p11[1], r3 = p11[2];
            int y0 = ((66*r0 + 129*g0 + 25*b0 + 128) >> 8) + 16;
            int y1v = ((66*r1 + 129*g1 + 25*b1 + 128) >> 8) + 16;
            int y2 = ((66*r2 + 129*g2 + 25*b2 + 128) >> 8) + 16;
            int y3 = ((66*r3 + 129*g3 + 25*b3 + 128) >> 8) + 16;
            yrow0[x] = (uint8_t)(y0 < 0 ? 0 : (y0 > 255 ? 255 : y0));
            if (x + 1 < w) yrow0[x + 1] = (uint8_t)(y1v < 0 ? 0 : (y1v > 255 ? 255 : y1v));
            if (y + 1 < h) {
                yrow1[x] = (uint8_t)(y2 < 0 ? 0 : (y2 > 255 ? 255 : y2));
                if (x + 1 < w) yrow1[x + 1] = (uint8_t)(y3 < 0 ? 0 : (y3 > 255 ? 255 : y3));
            }
            int bavg = (b0 + b1 + b2 + b3) >> 2;
            int gavg = (g0 + g1 + g2 + g3) >> 2;
            int ravg = (r0 + r1 + r2 + r3) >> 2;
            int u = ((-38*ravg - 74*gavg + 112*bavg + 128) >> 8) + 128;
            int v = ((112*ravg - 94*gavg - 18*bavg + 128) >> 8) + 128;
            uv[(x >> 1) * 2] = (uint8_t)(u < 0 ? 0 : (u > 255 ? 255 : u));
            uv[(x >> 1) * 2 + 1] = (uint8_t)(v < 0 ? 0 : (v > 255 ? 255 : v));
        }
    }
}

static void Nv12ToBgra(const uint8_t* yPlane, const uint8_t* uvPlane, int w, int h, uint8_t* bgra, int outStride) {
    for (int y = 0; y < h; ++y) {
        const uint8_t* yrow = yPlane + (size_t)y * w;
        const uint8_t* uvrow = uvPlane + (size_t)(y / 2) * (w / 2) * 2;
        uint8_t* out = bgra + (size_t)y * outStride;
        for (int x = 0; x < w; ++x) {
            int Y = yrow[x];
            int U = uvrow[(x / 2) * 2];
            int V = uvrow[(x / 2) * 2 + 1];
            int C = Y - 16; if (C < 0) C = 0;
            int D = U - 128;
            int E = V - 128;
            int R = (298 * C + 409 * E + 128) >> 8;
            int G = (298 * C - 100 * D - 208 * E + 128) >> 8;
            int B = (298 * C + 516 * D + 128) >> 8;
            out[x * 4 + 0] = (uint8_t)(B < 0 ? 0 : (B > 255 ? 255 : B));
            out[x * 4 + 1] = (uint8_t)(G < 0 ? 0 : (G > 255 ? 255 : G));
            out[x * 4 + 2] = (uint8_t)(R < 0 ? 0 : (R > 255 ? 255 : R));
            out[x * 4 + 3] = 255;
        }
    }
}

static void Nv12ToBgraPitched(const uint8_t* yPlane, int yPitch, const uint8_t* uvPlane, int uvPitch, int w, int h, uint8_t* bgra, int outStride) {
    for (int y = 0; y < h; ++y) {
        const uint8_t* yrow = yPlane + (size_t)y * yPitch;
        const uint8_t* uvrow = uvPlane + (size_t)(y / 2) * uvPitch;
        uint8_t* out = bgra + (size_t)y * outStride;
        for (int x = 0; x < w; ++x) {
            int Y = yrow[x];
            int U = uvrow[(x / 2) * 2];
            int V = uvrow[(x / 2) * 2 + 1];
            int C = Y - 16; if (C < 0) C = 0;
            int D = U - 128;
            int E = V - 128;
            int R = (298 * C + 409 * E + 128) >> 8;
            int G = (298 * C - 100 * D - 208 * E + 128) >> 8;
            int B = (298 * C + 516 * D + 128) >> 8;
            out[x * 4 + 0] = (uint8_t)(B < 0 ? 0 : (B > 255 ? 255 : B));
            out[x * 4 + 1] = (uint8_t)(G < 0 ? 0 : (G > 255 ? 255 : G));
            out[x * 4 + 2] = (uint8_t)(R < 0 ? 0 : (R > 255 ? 255 : R));
            out[x * 4 + 3] = 255;
        }
    }
}

static inline uint64_t SampleHash(const uint8_t* data, int w, int h, int stride) {
    uint64_t hash = 14695981039346656037ULL;
    int stepY = h / 32; if (stepY < 1) stepY = 1;
    int stepX = w / 32; if (stepX < 1) stepX = 1;
    for (int y = 0; y < h; y += stepY) {
        const uint8_t* row = data + (size_t)y * stride;
        for (int x = 0; x < w; x += stepX) {
            const uint8_t* px = row + (size_t)x * 4;
            hash ^= px[0]; hash *= 1099511628211ULL;
            hash ^= px[1]; hash *= 1099511628211ULL;
            hash ^= px[2]; hash *= 1099511628211ULL;
        }
    }
    return hash;
}

// ============================================================================
// H.264 / HEVC Encoder MFT wrapper
// ============================================================================

struct Encoder {
    IMFTransform* mft = nullptr;
    IMFMediaEventGenerator* gen = nullptr;
    bool async = false;
    bool hw = false;
    byte codec = 1;
    UINT32 width = 0, height = 0, fps = 30, bitrate = 0;
    uint64_t frameIndex = 0;
    std::vector<uint8_t> nv12;
    std::vector<uint8_t> outBytes;
    bool pendingForceKey = false;
    bool started = false;
    bool broken = false;
};

static bool ConfigureEncoderTypes(Encoder* e, IMFTransform* mft, bool async) {
    IMFMediaType* outType = nullptr;
    if (FAILED(MFCreateMediaType(&outType))) return false;
    outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outType->SetGUID(MF_MT_SUBTYPE, e->codec == 2 ? MFVideoFormat_HEVC : MFVideoFormat_H264);
    outType->SetUINT32(MF_MT_AVG_BITRATE, e->bitrate);
    MFSetAttributeSize(outType, MF_MT_FRAME_SIZE, e->width, e->height);
    MFSetAttributeRatio(outType, MF_MT_FRAME_RATE, e->fps, 1);
    MFSetAttributeRatio(outType, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (e->codec == 1) outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main);
    HRESULT hr = mft->SetOutputType(0, outType, 0);
    if (FAILED(hr) && e->codec == 1) {
        outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
        hr = mft->SetOutputType(0, outType, 0);
    }
    outType->Release();
    if (FAILED(hr)) return false;

    IMFMediaType* inType = nullptr;
    if (FAILED(MFCreateMediaType(&inType))) return false;
    inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    MFSetAttributeSize(inType, MF_MT_FRAME_SIZE, e->width, e->height);
    MFSetAttributeRatio(inType, MF_MT_FRAME_RATE, e->fps, 1);
    MFSetAttributeRatio(inType, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    inType->SetUINT32(MF_MT_DEFAULT_STRIDE, e->width);
    hr = mft->SetInputType(0, inType, 0);
    inType->Release();
    if (FAILED(hr)) return false;

    SetCodecApiBool(mft, CODECAPI_AVLowLatencyMode, true);
    SetCodecApiU32(mft, CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_CBR);
    SetCodecApiU32(mft, CODECAPI_AVEncCommonMeanBitRate, e->bitrate);
    SetCodecApiU32(mft, CODECAPI_AVEncCommonMaxBitRate, (ULONG)(e->bitrate + e->bitrate / 4));
    SetCodecApiU32(mft, CODECAPI_AVEncMPVDefaultBPictureCount, 0);
    SetCodecApiU32(mft, CODECAPI_AVEncMPVGOPSize, e->fps * 2);
    return true;
}

static bool InitEncoderMft(Encoder* e, IMFTransform* mft, bool async, bool hw) {
    // Must set low latency before configuring media types (otherwise the MFT buffers)
    IMFAttributes* attr = nullptr;
    if (SUCCEEDED(mft->GetAttributes(&attr)) && attr) {
        if (async) attr->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
        attr->SetUINT32(MF_LOW_LATENCY, TRUE);
        attr->Release();
    }
    if (!ConfigureEncoderTypes(e, mft, async)) return false;

    if (async) {
        HRESULT hr = mft->QueryInterface(IID_PPV_ARGS(&e->gen));
        if (FAILED(hr) || !e->gen) return false;
        mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    } else {
        mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    }
    e->mft = mft;
    e->async = async;
    e->hw = hw;
    e->started = true;
    e->broken = false;
    e->frameIndex = 0;
    return true;
}

static IMFTransform* EnumerateEncoderMft(byte codec, bool hardware, int& outIndexStart) {
    (void)outIndexStart;
    MFT_REGISTER_TYPE_INFO inInfo = { MFMediaType_Video, MFVideoFormat_NV12 };
    MFT_REGISTER_TYPE_INFO outInfo = { MFMediaType_Video, codec == 2 ? MFVideoFormat_HEVC : MFVideoFormat_H264 };
    IMFActivate** acts = nullptr; UINT32 count = 0;
    UINT32 flags = hardware ? (MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER) : (MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER);
    if (!hardware) flags = MFT_ENUM_FLAG_SYNCMFT;
    HRESULT hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, flags, &inInfo, &outInfo, &acts, &count);
    if (FAILED(hr) || count == 0 || !acts) return nullptr;

    // Order activations: prefer NVIDIA/AMD over Intel (Intel QSV needs extra stream-change handling).
    std::vector<UINT32> order;
    for (UINT32 i = 0; i < count; ++i) order.push_back(i);
    auto score = [&](UINT32 i) {
        std::string n = GetMftNameStr(acts[i]);
        if (n.find("NVIDIA") != std::string::npos) return 0;
        if (n.find("AMD") != std::string::npos || n.find("AMF") != std::string::npos) return 1;
        if (n.find("Intel") != std::string::npos) return 2;
        return 3;
    };
    std::stable_sort(order.begin(), order.end(), [&](UINT32 a, UINT32 b) { return score(a) < score(b); });

    IMFTransform* result = nullptr;
    for (UINT32 idx : order) {
        IMFTransform* mft = nullptr;
        if (SUCCEEDED(acts[idx]->ActivateObject(IID_PPV_ARGS(&mft))) && mft) {
            result = mft;
            // create with this activate until success/failure handled by caller; supply name? keep simple
            break;
        }
    }
    for (UINT32 i = 0; i < count; ++i) acts[i]->Release();
    CoTaskMemFree(acts);
    return result;
}

// More careful version that tries each activation and scores with friendly names
static IMFTransform* CreateHardwareEncoderMft(byte codec, bool* outAsync) {
    MFT_REGISTER_TYPE_INFO inInfo = { MFMediaType_Video, MFVideoFormat_NV12 };
    MFT_REGISTER_TYPE_INFO outInfo = { MFMediaType_Video, codec == 2 ? MFVideoFormat_HEVC : MFVideoFormat_H264 };
    IMFActivate** acts = nullptr; UINT32 count = 0;
    HRESULT hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE, &inInfo, &outInfo, &acts, &count);
    if (FAILED(hr) || count == 0 || !acts) return nullptr;
    // Pick best by name: NVIDIA works best; still return first if others.
    UINT32 best = 0; int bestScore = 100;
    for (UINT32 i = 0; i < count; ++i) {
        std::string n = GetMftNameStr(acts[i]);
        int s = 3;
        if (n.find("NVIDIA") != std::string::npos) s = 0;
        else if (n.find("AMD") != std::string::npos || n.find("AMF") != std::string::npos) s = 1;
        else if (n.find("Intel") != std::string::npos) s = 2;
        if (s < bestScore) { bestScore = s; best = i; }
    }
    IMFTransform* mft = nullptr;
    hr = acts[best]->ActivateObject(IID_PPV_ARGS(&mft));
    if (SUCCEEDED(hr) && mft) {
        IMFAttributes* ma = nullptr;
        if (SUCCEEDED(mft->GetAttributes(&ma)) && ma) {
            UINT32 a = 0; ma->GetUINT32(MF_TRANSFORM_ASYNC, &a);
            *outAsync = (a != 0);
            ma->Release();
        }
    } else {
        mft = nullptr;
    }
    for (UINT32 i = 0; i < count; ++i) acts[i]->Release();
    CoTaskMemFree(acts);
    return mft;
}

static IMFTransform* CreateSoftwareEncoderMft(byte codec) {
    MFT_REGISTER_TYPE_INFO inInfo = { MFMediaType_Video, MFVideoFormat_NV12 };
    MFT_REGISTER_TYPE_INFO outInfo = { MFMediaType_Video, codec == 2 ? MFVideoFormat_HEVC : MFVideoFormat_H264 };
    IMFActivate** acts = nullptr; UINT32 count = 0;
    HRESULT hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_SYNCMFT, &inInfo, &outInfo, &acts, &count);
    if (FAILED(hr) || count == 0 || !acts) return nullptr;
    IMFTransform* mft = nullptr;
    hr = acts[0]->ActivateObject(IID_PPV_ARGS(&mft));
    for (UINT32 i = 0; i < count; ++i) acts[i]->Release();
    CoTaskMemFree(acts);
    return (SUCCEEDED(hr) && mft) ? mft : nullptr;
}

static bool InitSoftwareEncoder(Encoder* e) {
    IMFTransform* mft = CreateSoftwareEncoderMft(e->codec);
    if (!mft && e->codec == 2) {
        e->codec = 1;
        mft = CreateSoftwareEncoderMft(e->codec);
    }
    if (!mft) return false;
    if (!InitEncoderMft(e, mft, false, false)) {
        // try toggling output profile? already handled; give up
        mft->Release();
        return false;
    }
    return true;
}

static bool InitHardwareEncoder(Encoder* e) {
    bool async = false;
    IMFTransform* mft = CreateHardwareEncoderMft(e->codec, &async);
    if (!mft) return false;
    if (!async) {
        // Sync hardware MFT
        if (InitEncoderMft(e, mft, false, true)) return true;
        mft->Release();
        return false;
    }
    if (!InitEncoderMft(e, mft, true, true)) {
        mft->Release();
        return false;
    }
    return true;
}

static void ReleaseEncoderMft(Encoder* e) {
    if (e->mft) {
        e->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        e->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
    }
    SafeReleaseT(e->gen);
    SafeReleaseT(e->mft);
}

XD_API void* XingDu_encoder_create(int width, int height, int fps, int bitrateBps, byte preferredCodec, byte* outActualCodec, byte* outIsHw) {
    EnsureMfStarted();
    if (outActualCodec) *outActualCodec = 1;
    if (outIsHw) *outIsHw = 0;
    if (width <= 0 || height <= 0) return nullptr;

    Encoder* e = new Encoder();
    e->width = (UINT32)width; e->height = (UINT32)height;
    e->fps = (UINT32)(fps > 0 ? fps : 30);
    e->bitrate = (UINT32)(bitrateBps > 50000 ? bitrateBps : 2000000);
    e->codec = preferredCodec == 0 ? 1 : preferredCodec;
    // keep even dimensions for NV12
    e->width &= ~1u; e->height &= ~1u;
    if (e->width < 2 || e->height < 2) { delete e; return nullptr; }
    e->nv12.resize((size_t)e->width * e->height * 3 / 2);

    bool ok = false;
    if (InitHardwareEncoder(e)) {
        ok = true;
        if (outActualCodec) *outActualCodec = e->codec;
        if (outIsHw) *outIsHw = 1;
    } else {
        ReleaseEncoderMft(e);
        if (e->codec == 2) {
            // fall back to H264 software
            e->codec = 1;
        }
        if (InitSoftwareEncoder(e)) {
            ok = true;
            if (outActualCodec) *outActualCodec = e->codec;
            if (outIsHw) *outIsHw = 0;
        }
    }
    if (!ok) { delete e; return nullptr; }
    return (void*)e;
}

XD_API void XingDu_encoder_destroy(void* enc) {
    Encoder* e = (Encoder*)enc;
    if (!e) return;
    ReleaseEncoderMft(e);
    delete e;
}

XD_API void XingDu_encoder_force_keyframe(void* enc) {
    Encoder* e = (Encoder*)enc;
    if (!e || !e->mft) return;
    SetCodecApiU32(e->mft, CODECAPI_AVEncVideoForceKeyFrame, 1);
    e->pendingForceKey = true;
}

XD_API int XingDu_encoder_set_bitrate(void* enc, int bitrateBps, int fps) {
    Encoder* e = (Encoder*)enc;
    if (!e || !e->mft) return -1;
    e->bitrate = (UINT32)(bitrateBps > 50000 ? bitrateBps : 2000000);
    if (fps > 0) e->fps = (UINT32)fps;
    SetCodecApiU32(e->mft, CODECAPI_AVEncCommonMeanBitRate, e->bitrate);
    SetCodecApiU32(e->mft, CODECAPI_AVEncCommonMaxBitRate, (ULONG)(e->bitrate + e->bitrate / 4));
    return 0;
}

static int EncodeSyncFrame(Encoder* e, const uint8_t* bgra, int stride, uint64_t timestampUs, uint8_t* outBuf, int outCapacity, byte* outIsKeyframe) {
    if (!e->mft) return -1;
    BgraToNv12(bgra, stride, (int)e->width, (int)e->height, e->nv12.data());
    LONGLONG dur = 10000000LL / (e->fps ? e->fps : 30);
    IMFSample* sample = CreateSampleFromBuffer(e->nv12.data(), e->nv12.size(), (LONGLONG)timestampUs * 10, dur);
    if (!sample) return -1;
    if (e->pendingForceKey) {
        SetCodecApiU32(e->mft, CODECAPI_AVEncVideoForceKeyFrame, 1);
        e->pendingForceKey = false;
    }
    HRESULT hr = e->mft->ProcessInput(0, sample, 0);
    sample->Release();
    if (FAILED(hr)) return -1;
    e->outBytes.clear();
    for (int tries = 0; tries < 8; ++tries) {
        MFT_OUTPUT_STREAM_INFO osi = {}; e->mft->GetOutputStreamInfo(0, &osi);
        MFT_OUTPUT_DATA_BUFFER ob = {}; ob.dwStreamID = 0; DWORD status = 0;
        IMFSample* os = nullptr;
        if (!(osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
            MFCreateSample(&os);
            IMFMediaBuffer* mb = nullptr; MFCreateMemoryBuffer(osi.cbSize > 0 ? osi.cbSize : 1024 * 1024, &mb);
            if (mb) { os->AddBuffer(mb); mb->Release(); }
            ob.pSample = os;
        }
        hr = e->mft->ProcessOutput(0, 1, &ob, &status);
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
            if (os) os->Release();
            if (ob.pEvents) ob.pEvents->Release();
            break;
        }
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
            // pick an output type
            for (DWORD i = 0; i < 16; ++i) {
                IMFMediaType* avail = nullptr;
                if (FAILED(e->mft->GetOutputAvailableType(0, i, &avail)) || !avail) break;
                GUID sub = GUID_NULL; avail->GetGUID(MF_MT_SUBTYPE, &sub);
                if (sub == MFVideoFormat_H264 || sub == MFVideoFormat_HEVC) {
                    if (SUCCEEDED(e->mft->SetOutputType(0, avail, 0))) { avail->Release(); break; }
                }
                avail->Release();
            }
            if (os) os->Release();
            if (ob.pEvents) ob.pEvents->Release();
            continue;
        }
        if (SUCCEEDED(hr) && ob.pSample) {
            CopySampleBytes(ob.pSample, e->outBytes);
            if (os) os->Release();
        } else {
            if (os) os->Release();
        }
        if (ob.pEvents) ob.pEvents->Release();
        if (SUCCEEDED(hr)) break;
    }
    if (e->outBytes.empty()) return -1;
    int len = (int)e->outBytes.size();
    if (len > outCapacity) return -1;
    memcpy(outBuf, e->outBytes.data(), len);
    if (outIsKeyframe) *outIsKeyframe = IsKeyframeStream(e->outBytes.data(), e->outBytes.size(), e->codec) ? 1 : 0;
    e->frameIndex++;
    return len;
}

static int EncodeAsyncFrame(Encoder* e, const uint8_t* bgra, int stride, uint64_t timestampUs, uint8_t* outBuf, int outCapacity, byte* outIsKeyframe) {
    if (!e->mft || !e->gen) return -1;
    BgraToNv12(bgra, stride, (int)e->width, (int)e->height, e->nv12.data());
    LONGLONG dur = 10000000LL / (e->fps ? e->fps : 30);
    IMFSample* inputSample = CreateSampleFromBuffer(e->nv12.data(), e->nv12.size(), (LONGLONG)timestampUs * 10, dur);
    if (!inputSample) return -1;
    if (e->pendingForceKey) {
        SetCodecApiU32(e->mft, CODECAPI_AVEncVideoForceKeyFrame, 1);
        e->pendingForceKey = false;
    }

    bool sentInput = false;
    bool gotOutput = false;
    int written = -1;
    uint64_t startTick = GetTickCount64();
    while (!gotOutput && GetTickCount64() - startTick < 500) {
        IMFMediaEvent* ev = nullptr;
        HRESULT hr = e->gen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
        if (FAILED(hr) || !ev) { Sleep(0); continue; }
        MediaEventType et = MEUnknown;
        ev->GetType(&et);
        if (et == METransformNeedInput) {
            if (!sentInput) {
                HRESULT hri = e->mft->ProcessInput(0, inputSample, 0);
                if (SUCCEEDED(hri)) {
                    sentInput = true;
                } else {
                    printf("[xingdu-media] hw ProcessInput failed 0x%08X\n", (unsigned)hri);
                    ev->Release();
                    inputSample->Release();
                    return -1;
                }
            }
        } else if (et == METransformHaveOutput) {
            for (int attempt = 0; attempt < 4 && !gotOutput; ++attempt) {
                MFT_OUTPUT_STREAM_INFO osi = {}; e->mft->GetOutputStreamInfo(0, &osi);
                MFT_OUTPUT_DATA_BUFFER ob = {}; ob.dwStreamID = 0; DWORD status = 0;
                IMFSample* osSample = nullptr;
                if (!(osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
                    MFCreateSample(&osSample);
                    IMFMediaBuffer* mb = nullptr; MFCreateMemoryBuffer(osi.cbSize > 0 ? osi.cbSize : 1024 * 1024, &mb);
                    if (mb) { osSample->AddBuffer(mb); mb->Release(); }
                    ob.pSample = osSample;
                }
                hr = e->mft->ProcessOutput(0, 1, &ob, &status);
                if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
                    // renegotiate output type
                    bool set = false;
                    for (DWORD i = 0; i < 16; ++i) {
                        IMFMediaType* avail = nullptr;
                        if (FAILED(e->mft->GetOutputAvailableType(0, i, &avail)) || !avail) break;
                        GUID sub = GUID_NULL; avail->GetGUID(MF_MT_SUBTYPE, &sub);
                        if (sub == MFVideoFormat_H264 || sub == MFVideoFormat_HEVC) {
                            if (SUCCEEDED(e->mft->SetOutputType(0, avail, 0))) { set = true; avail->Release(); break; }
                        }
                        avail->Release();
                    }
                    if (osSample) osSample->Release();
                    if (ob.pEvents) ob.pEvents->Release();
                    if (!set) break;
                    continue;
                }
                if (SUCCEEDED(hr) && ob.pSample) {
                    std::vector<uint8_t> bytes;
                    if (CopySampleBytes(ob.pSample, bytes) && !bytes.empty()) {
                        e->outBytes.swap(bytes);
                        gotOutput = true;
                    }
                }
                if (ob.pEvents) ob.pEvents->Release();
                if (osSample) osSample->Release();
                if (SUCCEEDED(hr)) break;
                if (hr != MF_E_TRANSFORM_STREAM_CHANGE) break;
            }
        } else if (et == MEError) {
            HRESULT est = S_OK; ev->GetStatus(&est);
            printf("[xingdu-media] hw encoder error event 0x%08X\n", (unsigned)est);
            ev->Release();
            inputSample->Release();
            return -1;
        }
        ev->Release();
    }
    inputSample->Release();
    if (!gotOutput || e->outBytes.empty()) return -1;
    int len = (int)e->outBytes.size();
    if (len > outCapacity) return -1;
    memcpy(outBuf, e->outBytes.data(), len);
    if (outIsKeyframe) *outIsKeyframe = IsKeyframeStream(e->outBytes.data(), e->outBytes.size(), e->codec) ? 1 : 0;
    e->frameIndex++;
    return len;
}

XD_API int XingDu_encoder_encode_bgra(void* enc, byte* bgraData, int bgraStride, uint64_t timestampUs, byte* outBuf, int outBufCapacity, byte* outIsKeyframe) {
    Encoder* e = (Encoder*)enc;
    if (!e || !bgraData || !outBuf || outBufCapacity <= 0) return -1;
    if (outIsKeyframe) *outIsKeyframe = 0;
    int rc;
    if (e->async) {
        rc = EncodeAsyncFrame(e, bgraData, bgraStride, timestampUs, outBuf, outBufCapacity, outIsKeyframe);
    } else {
        rc = EncodeSyncFrame(e, bgraData, bgraStride, timestampUs, outBuf, outBufCapacity, outIsKeyframe);
    }
    if (rc < 0) {
        // Automatic fallback to software encoder if hardware fails
        if (e->hw) {
            ReleaseEncoderMft(e);
            e->hw = false;
            e->async = false;
            e->codec = 1;
            if (InitSoftwareEncoder(e)) {
                rc = EncodeSyncFrame(e, bgraData, bgraStride, timestampUs, outBuf, outBufCapacity, outIsKeyframe);
            }
        }
    }
    return rc;
}

// ============================================================================
// Shared D3D11 + DXVA device manager + D3D9Ex interop context
// ============================================================================

struct D3DSharedContext {
    ID3D11Device* device = nullptr;
    ID3D11DeviceContext* context = nullptr;
    IMFDXGIDeviceManager* mgr = nullptr;
    UINT resetToken = 0;
    ID3D11VideoDevice* videoDevice = nullptr;
    ID3D11VideoContext* videoContext = nullptr;
    bool ready = false;
};
static D3DSharedContext g_d3d;
static SRWLOCK g_d3dLock = SRWLOCK_INIT;

static bool EnsureD3DSharedContext() {
    AcquireSRWLockExclusive(&g_d3dLock);
    if (!g_d3d.ready && g_d3d.device == nullptr) {
        D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            nullptr, 0, D3D11_SDK_VERSION, &g_d3d.device, &fl, &g_d3d.context);
        if (SUCCEEDED(hr) && g_d3d.device && g_d3d.context) {
            ID3D10Multithread* mt = nullptr;
            if (SUCCEEDED(g_d3d.context->QueryInterface(IID_PPV_ARGS(&mt))) && mt) {
                mt->SetMultithreadProtected(TRUE);
                mt->Release();
            }
            hr = MFCreateDXGIDeviceManager(&g_d3d.resetToken, &g_d3d.mgr);
            if (SUCCEEDED(hr) && g_d3d.mgr) hr = g_d3d.mgr->ResetDevice(g_d3d.device, g_d3d.resetToken);
            if (SUCCEEDED(hr)) hr = g_d3d.device->QueryInterface(IID_PPV_ARGS(&g_d3d.videoDevice));
            if (SUCCEEDED(hr)) hr = g_d3d.context->QueryInterface(IID_PPV_ARGS(&g_d3d.videoContext));
            if (SUCCEEDED(hr) && g_d3d.mgr && g_d3d.videoDevice && g_d3d.videoContext) g_d3d.ready = true;
        }
    }
    bool ok = g_d3d.ready;
    ReleaseSRWLockExclusive(&g_d3dLock);
    return ok;
}

struct Decoder {
    byte codec = 1;
    IMFTransform* mft = nullptr;
    UINT32 width = 0, height = 0;
    std::vector<uint8_t> lastBgra;
    std::vector<uint8_t> nv12Scratch;
    bool started = false;
    bool outputSet = false;
    bool d3dMode = false;
    ID3D11Texture2D* lastTex = nullptr;
    UINT lastSubresource = 0;
    UINT32 lastW = 0, lastH = 0;
    ID3D11Texture2D* stagingTex = nullptr;
    UINT32 stagingW = 0, stagingH = 0;
};

static IMFTransform* CreateDecoderMft(byte codec) {
    MFT_REGISTER_TYPE_INFO inInfo = { MFMediaType_Video, codec == 2 ? MFVideoFormat_HEVC : MFVideoFormat_H264 };
    MFT_REGISTER_TYPE_INFO outInfo = { MFMediaType_Video, MFVideoFormat_NV12 };
    IMFActivate** acts = nullptr; UINT32 count = 0;
    HRESULT hr = MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_SYNCMFT, &inInfo, &outInfo, &acts, &count);
    if (FAILED(hr) || count == 0 || !acts) {
        // try any flag
        hr = MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_SORTANDFILTER, &inInfo, &outInfo, &acts, &count);
    }
    if (FAILED(hr) || count == 0 || !acts) return nullptr;
    IMFTransform* mft = nullptr;
    for (UINT32 i = 0; i < count && !mft; ++i) {
        HRESULT hra = acts[i]->ActivateObject(IID_PPV_ARGS(&mft));
        if (FAILED(hra)) mft = nullptr;
    }
    for (UINT32 i = 0; i < count; ++i) acts[i]->Release();
    CoTaskMemFree(acts);
    return mft;
}

static bool SetupDecoderD3D(Decoder* d) {
    if (d->codec != 1) return false;
    if (!EnsureD3DSharedContext()) return false;
    IMFTransform* mft = CreateDecoderMft(d->codec);
    if (!mft) return false;
    IMFAttributes* attr = nullptr;
    UINT32 aware = 0;
    if (SUCCEEDED(mft->GetAttributes(&attr)) && attr) {
        attr->GetUINT32(MF_SA_D3D11_AWARE, &aware);
        attr->SetUINT32(MF_LOW_LATENCY, TRUE);
        attr->Release();
    }
    if (!aware) { mft->Release(); return false; }
    HRESULT hr = mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, (ULONG_PTR)g_d3d.mgr);
    if (FAILED(hr)) { mft->Release(); return false; }

    IMFMediaType* inType = nullptr; MFCreateMediaType(&inType);
    inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
    hr = mft->SetInputType(0, inType, 0);
    inType->Release();
    if (FAILED(hr)) { mft->Release(); return false; }

    bool set = false;
    for (DWORD i = 0; i < 16 && !set; ++i) {
        IMFMediaType* av = nullptr;
        if (FAILED(mft->GetOutputAvailableType(0, i, &av)) || !av) break;
        GUID sub = GUID_NULL; av->GetGUID(MF_MT_SUBTYPE, &sub);
        if (sub == MFVideoFormat_NV12) {
            if (SUCCEEDED(mft->SetOutputType(0, av, 0))) set = true;
        }
        av->Release();
    }
    if (!set) { mft->Release(); return false; }
    mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    d->mft = mft;
    d->d3dMode = true;
    d->started = true;
    return true;
}

static bool SetupDecoder(Decoder* d) {
    IMFTransform* mft = CreateDecoderMft(d->codec);
    if (!mft) return false;
    IMFAttributes* attr = nullptr;
    if (SUCCEEDED(mft->GetAttributes(&attr)) && attr) {
        attr->SetUINT32(MF_LOW_LATENCY, TRUE);
        attr->Release();
    }
    IMFMediaType* inType = nullptr; MFCreateMediaType(&inType);
    inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    inType->SetGUID(MF_MT_SUBTYPE, d->codec == 2 ? MFVideoFormat_HEVC : MFVideoFormat_H264);
    HRESULT hr = mft->SetInputType(0, inType, 0);
    inType->Release();
    if (FAILED(hr)) { printf("[xingdu-media] dec SetInputType 0x%08X\n", (unsigned)hr); mft->Release(); return false; }

    // Pick an output type from the decoder's available list.
    bool set = false;
    for (DWORD i = 0; i < 32; ++i) {
        IMFMediaType* avail = nullptr;
        if (FAILED(mft->GetOutputAvailableType(0, i, &avail)) || !avail) break;
        GUID sub = GUID_NULL; avail->GetGUID(MF_MT_SUBTYPE, &sub);
        UINT32 tw = 0, th = 0; MFGetAttributeSize(avail, MF_MT_FRAME_SIZE, &tw, &th);
        if (!set && (sub == MFVideoFormat_NV12 || sub == MFVideoFormat_RGB32 || sub == MFVideoFormat_ARGB32)) {
            HRESULT hro = mft->SetOutputType(0, avail, 0);
            if (SUCCEEDED(hro)) {
                set = true; d->outputSet = true;
                if (tw > 0 && th > 0) { d->width = tw; d->height = th; }
            }
        }
        avail->Release();
    }
    (void)set;
    mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    d->mft = mft;
    d->started = true;
    return true;
}

static bool SetDecoderOutputFromAvailable(Decoder* d) {
    for (DWORD i = 0; i < 32; ++i) {
        IMFMediaType* avail = nullptr;
        if (FAILED(d->mft->GetOutputAvailableType(0, i, &avail)) || !avail) break;
        GUID sub = GUID_NULL; avail->GetGUID(MF_MT_SUBTYPE, &sub);
        if (sub == MFVideoFormat_NV12 || sub == MFVideoFormat_RGB32 || sub == MFVideoFormat_ARGB32) {
            if (SUCCEEDED(d->mft->SetOutputType(0, avail, 0))) {
                UINT32 w = 0, h = 0;
                MFGetAttributeSize(avail, MF_MT_FRAME_SIZE, &w, &h);
                if (w > 0 && h > 0) { d->width = w; d->height = h; }
                avail->Release();
                d->outputSet = true;
                return true;
            }
        }
        avail->Release();
    }
    return false;
}

XD_API void* XingDu_decoder_create(byte codec) {
    EnsureMfStarted();
    Decoder* d = new Decoder();
    d->codec = codec == 2 ? 2 : 1;
    if (!SetupDecoderD3D(d) && !SetupDecoder(d)) { delete d; return nullptr; }
    return (void*)d;
}

XD_API void XingDu_decoder_destroy(void* dec) {
    Decoder* d = (Decoder*)dec;
    if (!d) return;
    SafeReleaseT(d->lastTex);
    SafeReleaseT(d->stagingTex);
    if (d->mft) {
        d->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        d->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        d->mft->Release();
    }
    delete d;
}

static bool ExtractNv12FromSample(IMFSample* sample, std::vector<uint8_t>& nv12, UINT32& outW, UINT32& outH) {
    IMFMediaBuffer* mb = nullptr;
    if (FAILED(sample->ConvertToContiguousBuffer(&mb)) || !mb) return false;
    BYTE* p = nullptr; DWORD len = 0;
    if (FAILED(mb->Lock(&p, nullptr, &len))) { mb->Release(); return false; }
    // Caller must know dimensions via d->width/height
    nv12.assign(p, p + len);
    mb->Unlock();
    mb->Release();
    return true;
}

static int DecodeD3DFrame(Decoder* d, const uint8_t* data, int len, uint64_t tsUs, UINT32* outW, UINT32* outH) {
    if (!d || !d->d3dMode || !d->mft) return -1;
    IMFSample* sample = CreateSampleFromBuffer(data, (size_t)len, (LONGLONG)tsUs * 10, 0);
    if (!sample) return -1;
    HRESULT hr = d->mft->ProcessInput(0, sample, 0);
    sample->Release();
    if (FAILED(hr)) return -1;

    for (int attempt = 0; attempt < 12; ++attempt) {
        MFT_OUTPUT_STREAM_INFO osi = {}; d->mft->GetOutputStreamInfo(0, &osi);
        MFT_OUTPUT_DATA_BUFFER ob = {}; ob.dwStreamID = 0; DWORD status = 0;
        IMFSample* osSample = nullptr;
        if (!(osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
            MFCreateSample(&osSample);
            IMFMediaBuffer* mb = nullptr; MFCreateMemoryBuffer(osi.cbSize > 0 ? osi.cbSize : 4 * 1024 * 1024, &mb);
            if (mb) { osSample->AddBuffer(mb); mb->Release(); }
            ob.pSample = osSample;
        }
        hr = d->mft->ProcessOutput(0, 1, &ob, &status);
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
            if (osSample) osSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            return 0;
        }
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
            if (osSample) osSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            if (!SetDecoderOutputFromAvailable(d)) return -1;
            continue;
        }
        if (FAILED(hr) || !ob.pSample) {
            if (osSample) osSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            return -1;
        }

        IMFMediaBuffer* mb = nullptr;
        ID3D11Texture2D* tex = nullptr;
        UINT subIdx = 0;
        if (SUCCEEDED(ob.pSample->GetBufferByIndex(0, &mb)) && mb) {
            IMFDXGIBuffer* dxb = nullptr;
            if (SUCCEEDED(mb->QueryInterface(IID_PPV_ARGS(&dxb))) && dxb) {
                IUnknown* res = nullptr;
                if (SUCCEEDED(dxb->GetResource(IID_PPV_ARGS(&res))) && res) {
                    res->QueryInterface(IID_PPV_ARGS(&tex));
                    res->Release();
                }
                dxb->GetSubresourceIndex(&subIdx);
                dxb->Release();
            }
            mb->Release();
        }
        UINT32 w = d->width, h = d->height;
        IMFMediaType* curType = nullptr;
        if (SUCCEEDED(d->mft->GetOutputCurrentType(0, &curType)) && curType) {
            UINT32 tw = 0, th = 0;
            if (SUCCEEDED(MFGetAttributeSize(curType, MF_MT_FRAME_SIZE, &tw, &th)) && tw > 0 && th > 0) { w = tw; h = th; }
            curType->Release();
        }
        if (ob.pEvents) ob.pEvents->Release();
        {
            IMFSample* releaseSample = ob.pSample ? ob.pSample : osSample;
            if (releaseSample) releaseSample->Release();
        }
        if (!tex) return -1;
        SafeReleaseT(d->lastTex);
        d->lastTex = tex;
        d->lastSubresource = subIdx;
        d->lastW = w; d->lastH = h;
        d->width = w; d->height = h;
        if (outW) *outW = w;
        if (outH) *outH = h;
        return 1;
    }
    return 0;
}

XD_API int XingDu_decoder_is_d3d(void* dec) {
    Decoder* d = (Decoder*)dec;
    return (d && d->d3dMode) ? 1 : 0;
}

XD_API int XingDu_decoder_is_ready(void* dec) {
    Decoder* d = (Decoder*)dec;
    return (d && (d->d3dMode || d->outputSet)) ? 1 : 0;
}

XD_API int XingDu_decoder_decode_d3d(void* dec, byte* annexbData, int annexbLen, uint64_t timestampUs, int* outWidth, int* outHeight) {
    Decoder* d = (Decoder*)dec;
    if (outWidth) *outWidth = 0;
    if (outHeight) *outHeight = 0;
    if (!d || !d->d3dMode || !annexbData || annexbLen <= 0) return -1;
    UINT32 w = 0, h = 0;
    int rc = DecodeD3DFrame(d, annexbData, annexbLen, timestampUs, &w, &h);
    if (rc == 1) {
        if (outWidth) *outWidth = (int)w;
        if (outHeight) *outHeight = (int)h;
    }
    return rc;
}

XD_API int XingDu_decoder_decode_annexb(void* dec, byte* annexbData, int annexbLen, uint64_t timestampUs, byte* outBgra, int outBgraStride, int outCapacity, int* outWidth, int* outHeight) {
    Decoder* d = (Decoder*)dec;
    if (outWidth) *outWidth = 0;
    if (outHeight) *outHeight = 0;
    if (!d || !d->mft || !annexbData || annexbLen <= 0) return -1;
    if (d->d3dMode) {
        UINT32 dw = 0, dh = 0;
        int rcd = DecodeD3DFrame(d, annexbData, annexbLen, timestampUs, &dw, &dh);
        if (rcd != 1) return rcd;
        if (!g_d3d.context || !d->lastTex || dw == 0 || dh == 0) return -1;
        if (d->stagingTex == nullptr || d->stagingW != dw || d->stagingH != dh) {
            SafeReleaseT(d->stagingTex);
            D3D11_TEXTURE2D_DESC sd = {};
            sd.Width = dw; sd.Height = dh; sd.MipLevels = 1; sd.ArraySize = 1;
            sd.Format = DXGI_FORMAT_NV12; sd.SampleDesc.Count = 1;
            sd.Usage = D3D11_USAGE_STAGING; sd.BindFlags = 0; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            if (FAILED(g_d3d.device->CreateTexture2D(&sd, nullptr, &d->stagingTex)) || !d->stagingTex) return -1;
            d->stagingW = dw; d->stagingH = dh;
        }
        g_d3d.context->CopySubresourceRegion(d->stagingTex, 0, 0, 0, 0, d->lastTex, d->lastSubresource, nullptr);
        D3D11_MAPPED_SUBRESOURCE mapped = {};
        if (FAILED(g_d3d.context->Map(d->stagingTex, 0, D3D11_MAP_READ, 0, &mapped))) return -1;
        const uint8_t* yPlane = (const uint8_t*)mapped.pData;
        const uint8_t* uvPlane = yPlane + (size_t)mapped.RowPitch * dh;
        size_t needed = (size_t)dw * dh * 4;
        if (d->lastBgra.size() < needed) d->lastBgra.resize(needed);
        Nv12ToBgraPitched(yPlane, (int)mapped.RowPitch, uvPlane, (int)mapped.RowPitch, (int)dw, (int)dh, d->lastBgra.data(), (int)(dw * 4));
        g_d3d.context->Unmap(d->stagingTex, 0);
        if (outWidth) *outWidth = (int)dw;
        if (outHeight) *outHeight = (int)dh;
        if (outBgra && outCapacity >= (int)needed && outBgraStride >= (int)(dw * 4)) {
            for (UINT32 y = 0; y < dh; ++y)
                memcpy(outBgra + (size_t)y * outBgraStride, d->lastBgra.data() + (size_t)y * dw * 4, (size_t)dw * 4);
            return 1;
        }
        return 2;
    }
    IMFSample* sample = CreateSampleFromBuffer(annexbData, (size_t)annexbLen, (LONGLONG)timestampUs * 10, 0);
    if (!sample) return -1;
    HRESULT hr = d->mft->ProcessInput(0, sample, 0);
    sample->Release();
    if (FAILED(hr)) { printf("[xingdu-media] dec ProcessInput 0x%08X len=%d\n", (unsigned)hr, annexbLen); return -1; }

    const int maxOutTries = 8;
    for (int attempt = 0; attempt < maxOutTries; ++attempt) {
        MFT_OUTPUT_STREAM_INFO osi = {}; d->mft->GetOutputStreamInfo(0, &osi);
        MFT_OUTPUT_DATA_BUFFER ob = {}; ob.dwStreamID = 0; DWORD status = 0;
        IMFSample* osSample = nullptr;
        if (!(osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
            MFCreateSample(&osSample);
            IMFMediaBuffer* mb = nullptr; MFCreateMemoryBuffer(osi.cbSize > 0 ? osi.cbSize : (d->width && d->height ? d->width * d->height * 3 / 2 : 4 * 1024 * 1024), &mb);
            if (mb) { osSample->AddBuffer(mb); mb->Release(); }
            ob.pSample = osSample;
        }
        hr = d->mft->ProcessOutput(0, 1, &ob, &status);
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
            if (osSample) osSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            if (!SetDecoderOutputFromAvailable(d)) return -1;
            continue;
        }
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
            if (osSample) osSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            return 0;
        }
        if (FAILED(hr) || !ob.pSample) {
            printf("[xingdu-media] dec ProcessOutput 0x%08X status=0x%X\n", (unsigned)hr, status);
            if (osSample) osSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            return -1;
        }

        // Query actual output size
        UINT32 w = d->width, h = d->height;
        IMFMediaType* curType = nullptr;
        if (SUCCEEDED(d->mft->GetOutputCurrentType(0, &curType)) && curType) {
            UINT32 tw = 0, th = 0;
            if (SUCCEEDED(MFGetAttributeSize(curType, MF_MT_FRAME_SIZE, &tw, &th)) && tw > 0 && th > 0) { w = tw; h = th; }
            curType->Release();
        }
        if (w == 0 || h == 0) {
            if (osSample) osSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            return -1;
        }
        d->width = w; d->height = h;

        IMFMediaBuffer* mb = nullptr;
        HRESULT hrb = ob.pSample->ConvertToContiguousBuffer(&mb);
        if (FAILED(hrb) || !mb) {
            if (osSample) osSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            return -1;
        }
        BYTE* p = nullptr; DWORD len = 0;
        if (FAILED(mb->Lock(&p, nullptr, &len))) {
            mb->Release();
            if (osSample) osSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            return -1;
        }
        size_t needed = (size_t)w * h * 4;
        if (d->lastBgra.size() < needed) d->lastBgra.resize(needed);
        // assume NV12
        size_t ySize = (size_t)w * h;
        if (len >= ySize * 3 / 2) {
            Nv12ToBgra(p, p + ySize, (int)w, (int)h, d->lastBgra.data(), (int)(w * 4));
        } else if (len >= needed) {
            memcpy(d->lastBgra.data(), p, needed);
        }
        mb->Unlock();
        mb->Release();
        {
            IMFSample* releaseSample = ob.pSample ? ob.pSample : osSample;
            if (releaseSample) releaseSample->Release();
        }
        if (ob.pEvents) ob.pEvents->Release();

        if (outWidth) *outWidth = (int)w;
        if (outHeight) *outHeight = (int)h;
        if (outBgra && outCapacity >= (int)needed && outBgraStride >= (int)(w * 4)) {
            for (UINT32 y = 0; y < h; ++y)
                memcpy(outBgra + (size_t)y * outBgraStride, d->lastBgra.data() + (size_t)y * w * 4, (size_t)w * 4);
            return 1; // written directly
        }
        return 2; // caller needs copy_last_bgra
    }
    return 0;
}

XD_API int XingDu_decoder_copy_last_bgra(void* dec, byte* outBgra, int outBgraStride, int outCapacity) {
    Decoder* d = (Decoder*)dec;
    if (!d || !outBgra || d->width == 0 || d->height == 0) return 0;
    size_t needed = (size_t)d->width * d->height * 4;
    if (d->lastBgra.size() < needed || outCapacity < (int)needed || outBgraStride < (int)(d->width * 4)) return 0;
    for (UINT32 y = 0; y < d->height; ++y)
        memcpy(outBgra + (size_t)y * outBgraStride, d->lastBgra.data() + (size_t)y * d->width * 4, (size_t)d->width * 4);
    return 1;
}

XD_API void XingDu_decoder_get_last_timing(void* dec, double* mftMs, double* nv12CopyMs, double* convertMs, int* convertUsedAvx2, int* fullRange) {
    if (mftMs) *mftMs = 0;
    if (nv12CopyMs) *nv12CopyMs = 0;
    if (convertMs) *convertMs = 0;
    if (convertUsedAvx2) *convertUsedAvx2 = 0;
    if (fullRange) *fullRange = 1;
}

XD_API void XingDu_decoder_get_last_hw_info(void* dec, int* usedHw, double* hwDecodeMs, double* hwReadbackMs, byte* fallbackReason, int reasonCapacity) {
    Decoder* d = (Decoder*)dec;
    if (usedHw) *usedHw = (d && d->d3dMode) ? 1 : 0;
    if (hwDecodeMs) *hwDecodeMs = 0;
    if (hwReadbackMs) *hwReadbackMs = 0;
    if (fallbackReason && reasonCapacity > 0) fallbackReason[0] = 0;
}

XD_API void XingDu_decoder_set_hw_mode(void* dec, int mode) {}

// ============================================================================
// D3D11 VideoProcessor -> shared BGRA texture -> D3D9Ex surface (WPF D3DImage)
// ============================================================================

struct Presenter {
    IDirect3D9Ex* d3d9 = nullptr;
    IDirect3DDevice9* dev9 = nullptr;
    IDirect3DTexture9* tex9 = nullptr;
    ID3D11Texture2D* outTex = nullptr;
    ID3D11VideoProcessorEnumerator* vpEnum = nullptr;
    ID3D11VideoProcessor* vp = nullptr;
    ID3D11VideoProcessorOutputView* outView = nullptr;
    ID3D11VideoProcessorInputView* inView = nullptr;
    IDirect3DSurface9* surface9 = nullptr;
    ID3D11Texture2D* lastInTex = nullptr;
    UINT lastInSub = 0xFFFFFFFF;
    int width = 0, height = 0;
};

static void ReleasePresenterOutput(Presenter* p) {
    SafeReleaseT(p->inView);
    SafeReleaseT(p->outView);
    SafeReleaseT(p->vp);
    SafeReleaseT(p->vpEnum);
    SafeReleaseT(p->surface9);
    SafeReleaseT(p->outTex);
    SafeReleaseT(p->tex9);
    p->lastInTex = nullptr;
    p->lastInSub = 0xFFFFFFFF;
    p->width = 0;
    p->height = 0;
}

XD_API void* XingDu_d3d_presenter_create() {
    EnsureMfStarted();
    if (!EnsureD3DSharedContext()) return nullptr;
    Presenter* p = new Presenter();
    HRESULT hr = Direct3DCreate9Ex(D3D_SDK_VERSION, &p->d3d9);
    if (FAILED(hr) || !p->d3d9) { delete p; return nullptr; }
    D3DPRESENT_PARAMETERS pp = {};
    pp.Windowed = TRUE;
    pp.SwapEffect = D3DSWAPEFFECT_DISCARD;
    pp.BackBufferFormat = D3DFMT_A8R8G8B8;
    pp.BackBufferWidth = 1;
    pp.BackBufferHeight = 1;
    pp.hDeviceWindow = GetDesktopWindow();
    hr = p->d3d9->CreateDevice(D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, GetDesktopWindow(),
        D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_FPU_PRESERVE | D3DCREATE_MULTITHREADED, &pp, &p->dev9);
    if (FAILED(hr) || !p->dev9) {
        hr = p->d3d9->CreateDevice(D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, GetDesktopWindow(),
            D3DCREATE_SOFTWARE_VERTEXPROCESSING | D3DCREATE_FPU_PRESERVE | D3DCREATE_MULTITHREADED, &pp, &p->dev9);
    }
    if (FAILED(hr) || !p->dev9) {
        SafeReleaseT(p->d3d9);
        delete p;
        return nullptr;
    }
    return p;
}

XD_API void XingDu_d3d_presenter_destroy(void* ptr) {
    Presenter* p = (Presenter*)ptr;
    if (!p) return;
    ReleasePresenterOutput(p);
    SafeReleaseT(p->dev9);
    SafeReleaseT(p->d3d9);
    delete p;
}

static bool EnsurePresenterOutput(Presenter* p, int w, int h) {
    if (p->width == w && p->height == h && p->outTex && p->surface9) return false;
    ReleasePresenterOutput(p);

    HANDLE sharedHandle = nullptr;
    HRESULT hrt = p->dev9->CreateTexture((UINT)w, (UINT)h, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &p->tex9, &sharedHandle);
    if (FAILED(hrt) || !p->tex9 || !sharedHandle) { ReleasePresenterOutput(p); return false; }
    hrt = p->tex9->GetSurfaceLevel(0, &p->surface9);
    if (FAILED(hrt) || !p->surface9) { ReleasePresenterOutput(p); return false; }
    hrt = g_d3d.device->OpenSharedResource(sharedHandle, IID_PPV_ARGS(&p->outTex));
    if (FAILED(hrt) || !p->outTex) {
        printf("[xingdu-media] D3D11 OpenSharedResource failed 0x%08X\n", (unsigned)hrt);
        ReleasePresenterOutput(p);
        return false;
    }

    D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd = {};
    cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    cd.InputFrameRate.Numerator = 60;
    cd.InputFrameRate.Denominator = 1;
    cd.InputWidth = (UINT)w;
    cd.InputHeight = (UINT)h;
    cd.OutputFrameRate.Numerator = 60;
    cd.OutputFrameRate.Denominator = 1;
    cd.OutputWidth = (UINT)w;
    cd.OutputHeight = (UINT)h;
    cd.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
    if (FAILED(g_d3d.videoDevice->CreateVideoProcessorEnumerator(&cd, &p->vpEnum)) || !p->vpEnum) { ReleasePresenterOutput(p); return false; }
    if (FAILED(g_d3d.videoDevice->CreateVideoProcessor(p->vpEnum, 0, &p->vp)) || !p->vp) { ReleasePresenterOutput(p); return false; }

    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd = {};
    ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    ovd.Texture2D.MipSlice = 0;
    if (FAILED(g_d3d.videoDevice->CreateVideoProcessorOutputView(p->outTex, p->vpEnum, &ovd, &p->outView)) || !p->outView) { ReleasePresenterOutput(p); return false; }

    p->width = w;
    p->height = h;
    return true;
}

XD_API int XingDu_d3d_presenter_present(void* decPtr, void* presPtr, void** outSurface, int* outSurfaceChanged, int* outWidth, int* outHeight) {
    if (outSurface) *outSurface = nullptr;
    if (outSurfaceChanged) *outSurfaceChanged = 0;
    if (outWidth) *outWidth = 0;
    if (outHeight) *outHeight = 0;
    Decoder* d = (Decoder*)decPtr;
    Presenter* p = (Presenter*)presPtr;
    if (!d || !p || !d->d3dMode || !d->lastTex || d->lastW == 0 || d->lastH == 0) return -1;
    if (!EnsureD3DSharedContext()) return -1;

    int w = (int)d->lastW, h = (int)d->lastH;
    bool created = EnsurePresenterOutput(p, w, h);
    if (!p->outTex || !p->surface9 || !p->vp || !p->outView) return -1;

    if (p->lastInTex != d->lastTex || p->lastInSub != d->lastSubresource || !p->inView) {
        SafeReleaseT(p->inView);
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd = {};
        ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        ivd.Texture2D.MipSlice = 0;
        ivd.Texture2D.ArraySlice = d->lastSubresource;
        HRESULT hri = g_d3d.videoDevice->CreateVideoProcessorInputView(d->lastTex, p->vpEnum, &ivd, &p->inView);
        if (FAILED(hri) || !p->inView) {
            printf("[xingdu-media] CreateVideoProcessorInputView failed 0x%08X sub=%u\n", (unsigned)hri, d->lastSubresource);
            return -1;
        }
        p->lastInTex = d->lastTex;
        p->lastInSub = d->lastSubresource;
    }

    RECT rc = { 0, 0, w, h };
    ID3D11VideoContext* vc = g_d3d.videoContext;
    vc->VideoProcessorSetStreamSourceRect(p->vp, 0, TRUE, &rc);
    vc->VideoProcessorSetStreamDestRect(p->vp, 0, TRUE, &rc);
    vc->VideoProcessorSetOutputTargetRect(p->vp, TRUE, &rc);
    D3D11_VIDEO_PROCESSOR_STREAM st = {};
    st.Enable = TRUE;
    st.OutputIndex = 0;
    st.InputFrameOrField = 0;
    st.pInputSurface = p->inView;
    HRESULT hr = vc->VideoProcessorBlt(p->vp, p->outView, 0, 1, &st);
    if (FAILED(hr)) {
        printf("[xingdu-media] VideoProcessorBlt failed 0x%08X\n", (unsigned)hr);
        return -1;
    }
    g_d3d.context->Flush();
    if (outSurface) *outSurface = (void*)p->surface9;
    if (outSurfaceChanged) *outSurfaceChanged = created ? 1 : 0;
    if (outWidth) *outWidth = w;
    if (outHeight) *outHeight = h;
    return 1;
}

// ============================================================================
// DXGI Desktop Duplication capture
// ============================================================================

struct ScreenCapturer {
    ID3D11Device* device = nullptr;
    ID3D11DeviceContext* context = nullptr;
    IDXGIOutputDuplication* dupl = nullptr;
    ID3D11Texture2D* staging = nullptr;
    int width = 0, height = 0;
    bool hasFrame = false;
    bool initialized = false;

    ~ScreenCapturer() { Shutdown(); }

    void Shutdown() {
        SafeReleaseT(dupl);
        SafeReleaseT(staging);
        SafeReleaseT(context);
        SafeReleaseT(device);
        initialized = false;
        hasFrame = false;
        width = height = 0;
    }

    bool Init() {
        Shutdown();
        D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
        D3D_FEATURE_LEVEL got = D3D_FEATURE_LEVEL_11_0;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels, 2, D3D11_SDK_VERSION, &device, &got, &context);
        if (FAILED(hr) || !device) return false;

        IDXGIDevice* dxgiDevice = nullptr;
        hr = device->QueryInterface(IID_PPV_ARGS(&dxgiDevice));
        if (FAILED(hr) || !dxgiDevice) return false;
        IDXGIAdapter* adapter = nullptr;
        hr = dxgiDevice->GetAdapter(&adapter);
        dxgiDevice->Release();
        if (FAILED(hr) || !adapter) return false;

        IDXGIOutput* output = nullptr;
        hr = adapter->EnumOutputs(0, &output);
        adapter->Release();
        if (FAILED(hr) || !output) return false;

        DXGI_OUTPUT_DESC odesc = {};
        output->GetDesc(&odesc);
        width = odesc.DesktopCoordinates.right - odesc.DesktopCoordinates.left;
        height = odesc.DesktopCoordinates.bottom - odesc.DesktopCoordinates.top;
        if (width <= 0 || height <= 0) { output->Release(); return false; }

        IDXGIOutput1* output1 = nullptr;
        hr = output->QueryInterface(IID_PPV_ARGS(&output1));
        output->Release();
        if (FAILED(hr) || !output1) return false;
        hr = output1->DuplicateOutput(device, &dupl);
        output1->Release();
        if (FAILED(hr) || !dupl) {
            printf("[xingdu-media] DuplicateOutput failed 0x%08X\n", (unsigned)hr);
            return false;
        }

        D3D11_TEXTURE2D_DESC td = {};
        td.Width = (UINT)width; td.Height = (UINT)height;
        td.MipLevels = 1; td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_STAGING;
        td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        hr = device->CreateTexture2D(&td, nullptr, &staging);
        if (FAILED(hr) || !staging) return false;
        initialized = true;
        return true;
    }
};

XD_API void* XingDu_dxgi_capturer_create(int* outScreenW, int* outScreenH) {
    ScreenCapturer* cap = new ScreenCapturer();
    if (!cap->Init()) {
        // fallback to system metrics size even if duplication cannot start yet
        cap->width = GetSystemMetrics(SM_CXSCREEN);
        cap->height = GetSystemMetrics(SM_CYSCREEN);
    }
    if (outScreenW) *outScreenW = cap->width;
    if (outScreenH) *outScreenH = cap->height;
    return (void*)cap;
}

XD_API void XingDu_dxgi_capturer_destroy(void* p) {
    ScreenCapturer* cap = (ScreenCapturer*)p;
    delete cap;
}

static void ScaleBgraBilinear(const uint8_t* src, int sw, int sh, int srcStride, uint8_t* dst, int dw, int dh, int dstStride) {
    for (int y = 0; y < dh; ++y) {
        float fy = ((y + 0.5f) * sh / dh) - 0.5f;
        int y0 = (int)floorf(fy); float wy = fy - y0;
        if (y0 < 0) { y0 = 0; wy = 0; }
        int y1 = y0 + 1; if (y1 >= sh) { y1 = sh - 1; wy = 0; }
        const uint8_t* r0 = src + (size_t)y0 * srcStride;
        const uint8_t* r1 = src + (size_t)y1 * srcStride;
        uint8_t* outRow = dst + (size_t)y * dstStride;
        for (int x = 0; x < dw; ++x) {
            float fx = ((x + 0.5f) * sw / dw) - 0.5f;
            int x0 = (int)floorf(fx); float wx = fx - x0;
            if (x0 < 0) { x0 = 0; wx = 0; }
            int x1 = x0 + 1; if (x1 >= sw) { x1 = sw - 1; wx = 0; }
            const uint8_t* p00 = r0 + (size_t)x0 * 4;
            const uint8_t* p01 = r0 + (size_t)x1 * 4;
            const uint8_t* p10 = r1 + (size_t)x0 * 4;
            const uint8_t* p11 = r1 + (size_t)x1 * 4;
            for (int c = 0; c < 4; ++c) {
                float top = p00[c] * (1 - wx) + p01[c] * wx;
                float bot = p10[c] * (1 - wx) + p11[c] * wx;
                float v = top * (1 - wy) + bot * wy;
                outRow[x * 4 + c] = (uint8_t)(v < 0 ? 0 : (v > 255 ? 255 : v + 0.5f));
            }
        }
    }
}

XD_API int XingDu_dxgi_capturer_grab_bgra(void* p, int dstWidth, int dstHeight, byte* outBgra, int outStride, uint64_t* outFrameHash) {
    ScreenCapturer* cap = (ScreenCapturer*)p;
    if (!cap || !outBgra || dstWidth <= 0 || dstHeight <= 0) return -1;
    if (outFrameHash) *outFrameHash = 0;
    if (!cap->initialized || !cap->dupl) {
        if (!cap->Init()) {
            // fall back to GDI screen copy
            HDC screenDC = GetDC(nullptr);
            HDC memDC = CreateCompatibleDC(screenDC);
            BITMAPINFO bmi = {}; bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = dstWidth; bmi.bmiHeader.biHeight = -dstHeight;
            bmi.bmiHeader.biPlanes = 1; bmi.bmiHeader.biBitCount = 32; bmi.bmiHeader.biCompression = BI_RGB;
            void* bits = nullptr;
            HBITMAP hbmp = CreateDIBSection(screenDC, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
            HGDIOBJ old = SelectObject(memDC, hbmp);
            SetStretchBltMode(memDC, HALFTONE);
            StretchBlt(memDC, 0, 0, dstWidth, dstHeight, screenDC, 0, 0, GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN), SRCCOPY);
            for (int y = 0; y < dstHeight; ++y)
                memcpy(outBgra + (size_t)y * outStride, (uint8_t*)bits + (size_t)y * dstWidth * 4, (size_t)dstWidth * 4);
            SelectObject(memDC, old); DeleteObject(hbmp); DeleteDC(memDC); ReleaseDC(nullptr, screenDC);
            if (outFrameHash) *outFrameHash = SampleHash(outBgra, dstWidth, dstHeight, outStride);
            return 1;
        }
    }

    DXGI_OUTDUPL_FRAME_INFO info = {};
    IDXGIResource* resource = nullptr;
    HRESULT hr = cap->dupl->AcquireNextFrame(cap->hasFrame ? 0 : 100, &info, &resource);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT) return 0;
    if (hr == DXGI_ERROR_ACCESS_LOST) {
        cap->Shutdown();
        return -1;
    }
    if (FAILED(hr) || !resource) {
        if (hr == DXGI_ERROR_SESSION_DISCONNECTED) return -10;
        return -1;
    }
    ID3D11Texture2D* tex = nullptr;
    hr = resource->QueryInterface(IID_PPV_ARGS(&tex));
    resource->Release();
    if (FAILED(hr) || !tex) { cap->dupl->ReleaseFrame(); return -1; }

    cap->context->CopyResource(cap->staging, tex);
    tex->Release();

    D3D11_MAPPED_SUBRESOURCE mapped = {};
    hr = cap->context->Map(cap->staging, 0, D3D11_MAP_READ, 0, &mapped);
    if (FAILED(hr)) {
        cap->dupl->ReleaseFrame();
        return -1;
    }
    const uint8_t* src = (const uint8_t*)mapped.pData;
    int sw = cap->width, sh = cap->height;
    if (dstWidth == sw && dstHeight == sh) {
        for (int y = 0; y < sh; ++y)
            memcpy(outBgra + (size_t)y * outStride, src + (size_t)y * mapped.RowPitch, (size_t)sw * 4);
    } else {
        ScaleBgraBilinear(src, sw, sh, (int)mapped.RowPitch, outBgra, dstWidth, dstHeight, outStride);
    }
    cap->context->Unmap(cap->staging, 0);
    cap->dupl->ReleaseFrame();
    cap->hasFrame = true;
    if (outFrameHash) *outFrameHash = SampleHash(outBgra, dstWidth, dstHeight, outStride);
    return 1;
}

XD_API int XingDu_capture_hwnd_bgra(void* hwnd, int dstWidth, int dstHeight, byte* outBgra, int outStride, uint64_t* outFrameHash) {
    if (outFrameHash) *outFrameHash = 0;
    if (!hwnd || !outBgra || dstWidth <= 0 || dstHeight <= 0) return -1;
    RECT rc = {};
    if (!GetWindowRect((HWND)hwnd, &rc)) return -1;
    int sw = rc.right - rc.left, sh = rc.bottom - rc.top;
    if (sw <= 0 || sh <= 0) return -1;

    HDC screenDC = GetDC(nullptr);
    HDC srcDC = CreateCompatibleDC(screenDC);
    BITMAPINFO bmi = {}; bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = sw; bmi.bmiHeader.biHeight = -sh;
    bmi.bmiHeader.biPlanes = 1; bmi.bmiHeader.biBitCount = 32; bmi.bmiHeader.biCompression = BI_RGB;
    void* srcBits = nullptr;
    HBITMAP srcBmp = CreateDIBSection(screenDC, &bmi, DIB_RGB_COLORS, &srcBits, nullptr, 0);
    HGDIOBJ oldSrc = SelectObject(srcDC, srcBmp);
    bool captured = PrintWindow((HWND)hwnd, srcDC, 2) != FALSE;
    if (!captured) {
        HDC wndDC = GetWindowDC((HWND)hwnd);
        if (wndDC) {
            captured = BitBlt(srcDC, 0, 0, sw, sh, wndDC, 0, 0, SRCCOPY) != FALSE;
            ReleaseDC((HWND)hwnd, wndDC);
        }
    }
    if (!captured) {
        SelectObject(srcDC, oldSrc); DeleteObject(srcBmp); DeleteDC(srcDC); ReleaseDC(nullptr, screenDC);
        return -1;
    }

    if (dstWidth == sw && dstHeight == sh) {
        for (int y = 0; y < sh; ++y)
            memcpy(outBgra + (size_t)y * outStride, (uint8_t*)srcBits + (size_t)y * sw * 4, (size_t)sw * 4);
    } else {
        HDC dstDC = CreateCompatibleDC(screenDC);
        BITMAPINFO bmi2 = {}; bmi2.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        bmi2.bmiHeader.biWidth = dstWidth; bmi2.bmiHeader.biHeight = -dstHeight;
        bmi2.bmiHeader.biPlanes = 1; bmi2.bmiHeader.biBitCount = 32; bmi2.bmiHeader.biCompression = BI_RGB;
        void* dstBits = nullptr;
        HBITMAP dstBmp = CreateDIBSection(screenDC, &bmi2, DIB_RGB_COLORS, &dstBits, nullptr, 0);
        HGDIOBJ oldDst = SelectObject(dstDC, dstBmp);
        SetStretchBltMode(dstDC, HALFTONE);
        SetBrushOrgEx(dstDC, 0, 0, nullptr);
        StretchBlt(dstDC, 0, 0, dstWidth, dstHeight, srcDC, 0, 0, sw, sh, SRCCOPY);
        for (int y = 0; y < dstHeight; ++y)
            memcpy(outBgra + (size_t)y * outStride, (uint8_t*)dstBits + (size_t)y * dstWidth * 4, (size_t)dstWidth * 4);
        SelectObject(dstDC, oldDst); DeleteObject(dstBmp); DeleteDC(dstDC);
    }
    SelectObject(srcDC, oldSrc); DeleteObject(srcBmp); DeleteDC(srcDC); ReleaseDC(nullptr, screenDC);
    if (outFrameHash) *outFrameHash = SampleHash(outBgra, dstWidth, dstHeight, outStride);
    return 1;
}

// ============================================================================
// Desktop helpers / audio / misc
// ============================================================================

static void WriteUtf8(byte* buf, int cap, const char* text) {
    if (!buf || cap <= 0) return;
    int n = (int)strlen(text);
    if (n > cap - 1) n = cap - 1;
    memcpy(buf, text, n);
    buf[n] = 0;
}

XD_API int XingDu_sync_thread_to_input_desktop(byte* outNameUtf8, int nameCap) {
    HDESK desk = OpenInputDesktop(0, FALSE, GENERIC_ALL);
    if (!desk) {
        WriteUtf8(outNameUtf8, nameCap, "Winlogon");
        return -5;
    }
    WCHAR name[128] = {0}; DWORD needed = 0;
    if (GetUserObjectInformationW(desk, UOI_NAME, name, sizeof(name) - 2, &needed)) {
        char aname[128] = {0};
        WideCharToMultiByte(CP_UTF8, 0, name, -1, aname, sizeof(aname), nullptr, nullptr);
        WriteUtf8(outNameUtf8, nameCap, aname);
    } else {
        WriteUtf8(outNameUtf8, nameCap, "Default");
    }
    SetThreadDesktop(desk);
    CloseDesktop(desk);
    return 0;
}

XD_API int XingDu_get_input_desktop_state(byte* outNameUtf8, int nameCap) {
    HDESK desk = OpenInputDesktop(0, FALSE, GENERIC_READ);
    if (!desk) {
        WriteUtf8(outNameUtf8, nameCap, "Winlogon");
        return -5;
    }
    WCHAR name[128] = {0}; DWORD needed = 0;
    if (GetUserObjectInformationW(desk, UOI_NAME, name, sizeof(name) - 2, &needed)) {
        char aname[128] = {0};
        WideCharToMultiByte(CP_UTF8, 0, name, -1, aname, sizeof(aname), nullptr, nullptr);
        WriteUtf8(outNameUtf8, nameCap, aname);
    } else {
        WriteUtf8(outNameUtf8, nameCap, "Default");
    }
    CloseDesktop(desk);
    return 0;
}

XD_API int XingDu_set_tailscale_json(const char* routes) { return 0; }
XD_API int XingDu_media_startup() { EnsureMfStarted(); return 0; }
XD_API void XingDu_media_set_convert_mode(int mode) { InterlockedExchange(&g_convertMode, mode); }
XD_API int XingDu_media_get_convert_mode() { return (int)InterlockedCompareExchange(&g_convertMode, 0, 0); }

// Audio: phase 1 stubs (callers degrade to silent)
XD_API void* XingDu_aac_encoder_create(int sampleRate, int channels, int bitrateBps) { return nullptr; }
XD_API void XingDu_aac_encoder_destroy(void* enc) {}
XD_API int XingDu_aac_encoder_encode_pcm16(void* enc, short* pcmSamples, int frameCount, uint64_t timestampUs, byte* outAac, int outCapacity) { return -1; }
XD_API void* XingDu_aac_decoder_create(int sampleRate, int channels) { return nullptr; }
XD_API void XingDu_aac_decoder_destroy(void* dec) {}
XD_API int XingDu_aac_decoder_decode_pcm16(void* dec, byte* aacData, int aacLen, uint64_t timestampUs, short* outPcm16, int maxSamples) { return 0; }
XD_API void* XingDu_wasapi_loopback_create(byte muteHostSpeakers) { return nullptr; }
XD_API void XingDu_wasapi_loopback_set_mute_host(void* cap, byte muteHostSpeakers) {}
XD_API int XingDu_wasapi_loopback_read_pcm16(void* cap, short* outPcm16, int maxFrames) { return 0; }
XD_API void XingDu_wasapi_loopback_destroy(void* cap) {}
XD_API void* XingDu_waveout_create(int sampleRate, int channels) { return nullptr; }
XD_API int XingDu_waveout_submit_pcm16(void* player, short* pcmSamples, int sampleCount) { return 0; }
XD_API void XingDu_waveout_reset(void* player) {}
XD_API void XingDu_waveout_destroy(void* player) {}
