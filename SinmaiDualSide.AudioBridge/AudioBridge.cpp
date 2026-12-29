// SinmaiDualSide.AudioBridge — Native x64 WASAPI Exclusive + Lock-Free Shared-Memory Mixer Bridge.
// Host keeps native WASAPI Exclusive (0ms added latency when unsplit / for 1P when split).
// Sidecar runs against an in-memory virtual WASAPI render device phase-locked to Host's hardware frame clock,
// streaming 2P PCM into a strict lock-free SPSC ring buffer mixed inside Host's IAudioRenderClient::ReleaseBuffer
// on Windows' native Pro Audio thread (completely immune to Mono GC pauses).

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#include <windows.h>
#include <initguid.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <audiopolicy.h>
#include <functiondiscoverykeys_devpkey.h>
#include <ksmedia.h>
#include <avrt.h>
#include <mmsystem.h>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <cstdio>
#include <algorithm>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "avrt.lib")
#pragma comment(lib, "winmm.lib")

#ifndef PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION
#define PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION 0x4
#endif

namespace {

static constexpr uint32_t kShmMagic = 0x53444142u; // 'SDAB'
static constexpr uint32_t kShmVersion = 3u;
static constexpr uint32_t kRingCapacityFrames = 16384u; // power of two (~341ms @ 48kHz)
static constexpr uint32_t kRingMask = kRingCapacityFrames - 1u;
static constexpr uint32_t kMaxBlockAlign = 32u; // up to 8ch * 4B
static constexpr uint32_t kRingBytes = kRingCapacityFrames * kMaxBlockAlign;
static constexpr uint32_t kMinRingLeadFrames = 192u; // 4.0ms @ 48kHz

static inline uint32_t CalcRingLeadFrames(uint32_t sampleRate) {
    return std::max<uint32_t>(kMinRingLeadFrames, sampleRate / 250u);
}

enum SampleEncoding : uint32_t {
    kEncUnknown = 0,
    kEncFloat32 = 1,
    kEncInt32   = 2,
    kEncInt16   = 3,
};

#pragma warning(push)
#pragma warning(disable : 4324)
struct alignas(64) SharedAudioHeader {
    uint32_t magic;
    uint32_t version;
    std::atomic<uint32_t> hostReady;
    std::atomic<uint32_t> mixEnabled;
    std::atomic<uint32_t> mixEpoch;
    std::atomic<uint32_t> hostShareMode; // 0 = Shared, 1 = Exclusive
    uint32_t hostChannels;
    uint32_t hostSampleRate;
    uint32_t hostBitsPerSample;
    uint32_t hostBlockAlign;
    uint32_t hostEncoding;
    uint32_t hostBufferFrames;
    uint32_t hostPeriodFrames;
    int64_t  hostPeriodHns;
    uint32_t hostStreamFlags;
    uint32_t hostSharedMinPeriodFrames;
    uint32_t hostDefPeriodFrames;
    uint32_t hostMinPeriodFrames;
    uint32_t hostPollTuned; // 0=untuned, 1=tuned low-latency, 2=fallback to original
    uint32_t hostFormatBytes;
    uint8_t  hostFormatRaw[64]; // WAVEFORMATEXTENSIBLE (40B)

    // Sidecar negotiated format (usually identical to Host)
    std::atomic<uint32_t> sidecarReady;
    std::atomic<uint32_t> sidecarNeedsTick;
    uint32_t sidecarChannels;
    uint32_t sidecarSampleRate;
    uint32_t sidecarBitsPerSample;
    uint32_t sidecarBlockAlign;
    uint32_t sidecarEncoding;

    // Strict SPSC ring indices: writeFrame is written only by Sidecar, readFrame only by Host audio thread.
    alignas(64) std::atomic<uint64_t> writeFrame;
    alignas(64) std::atomic<uint64_t> readFrame;
    alignas(64) std::atomic<uint64_t> hostFrameClock;
    std::atomic<uint64_t> sidecarFrameClock;
    std::atomic<uint32_t> hostLastBurstFrames;
    std::atomic<uint64_t> hostCallbacks;
    std::atomic<uint64_t> sidecarCallbacks;
    std::atomic<uint64_t> mixUnderruns;
    std::atomic<uint64_t> mixOverruns;

    alignas(64) uint8_t ringData[kRingBytes];
};
#pragma warning(pop)

struct AudioBridgeStatus {
    int32_t initialized;
    int32_t hookInstalled;
    int32_t hostReady;
    int32_t isExclusive;
    uint32_t channels;
    uint32_t sampleRate;
    uint32_t bitsPerSample;
    uint32_t encoding;
    uint32_t bufferFrames;
    uint32_t periodFrames;
    uint32_t hostStreamFlags;
    uint32_t sidecarChannels;
    uint32_t sidecarSampleRate;
    uint32_t sidecarBitsPerSample;
    uint32_t sidecarEncoding;
    uint32_t sharedMinPeriodFrames;
    uint64_t hostFrameClock;
    uint64_t sidecarFrameClock;
    uint64_t hostCallbacks;
    uint64_t sidecarCallbacks;
    uint64_t mixUnderruns;
    uint64_t mixOverruns;
    uint32_t hostDefPeriodFrames;
    uint32_t hostMinPeriodFrames;
    uint32_t hostPollTuned;
};
static_assert(sizeof(AudioBridgeStatus) == 128, "AudioBridgeStatus layout mismatch");

static bool g_initialized = false;
static bool g_isHost = false;
static bool g_hookInstalled = false;
static bool g_timerPeriodRaised = false;
static HANDLE g_shmHandle = nullptr;
static SharedAudioHeader* g_shm = nullptr;
static HANDLE g_tickEvent = nullptr;

// Host-audio-thread-only mixer state (strictly single-writer)
static uint32_t g_mixObservedEpoch = 0;
static bool g_mixPrimed = false;
static std::atomic<uint32_t> g_hostDelayResetEpoch{0};

using CoCreateInstanceFn = HRESULT(WINAPI*)(REFCLSID, LPUNKNOWN, DWORD, REFIID, LPVOID*);
static CoCreateInstanceFn g_origCoCreateInstance = nullptr;
static void** g_iatSlot = nullptr;

static void ConfigureRealtimeProcessTimer() {
    // Prevent Windows 11 EcoQoS / background window throttling from coarsening Sleep(1) to 15.625ms in Sidecar.
    PROCESS_POWER_THROTTLING_STATE pts{};
    pts.Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION;
    pts.ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED | PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
    pts.StateMask = 0;
    SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, &pts, sizeof(pts));

    if (!g_timerPeriodRaised && timeBeginPeriod(1) == TIMERR_NOERROR) {
        g_timerPeriodRaised = true;
    }
}

static void BoostAudioThreadOnce(std::atomic<bool>& boosted) {
    if (!boosted.exchange(true, std::memory_order_relaxed)) {
        DWORD taskIdx = 0;
        AvSetMmThreadCharacteristicsA("Pro Audio", &taskIdx);
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
    }
}

static void CleanupInitFailure() {
    if (g_tickEvent) {
        CloseHandle(g_tickEvent);
        g_tickEvent = nullptr;
    }
    if (g_shm) {
        UnmapViewOfFile(g_shm);
        g_shm = nullptr;
    }
    if (g_shmHandle) {
        CloseHandle(g_shmHandle);
        g_shmHandle = nullptr;
    }
    if (g_timerPeriodRaised) {
        timeEndPeriod(1);
        g_timerPeriodRaised = false;
    }
}

static SampleEncoding DetectEncoding(const WAVEFORMATEX* wf) {
    if (!wf) return kEncUnknown;
    if (wf->wFormatTag == WAVE_FORMAT_IEEE_FLOAT && wf->wBitsPerSample == 32)
        return kEncFloat32;
    if (wf->wFormatTag == WAVE_FORMAT_PCM) {
        if (wf->wBitsPerSample == 32) return kEncInt32;
        if (wf->wBitsPerSample == 16) return kEncInt16;
    }
    if (wf->wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf->cbSize >= 22) {
        const auto* ext = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(wf);
        if (IsEqualGUID(ext->SubFormat, KSDATAFORMAT_SUBTYPE_IEEE_FLOAT) && wf->wBitsPerSample == 32)
            return kEncFloat32;
        if (IsEqualGUID(ext->SubFormat, KSDATAFORMAT_SUBTYPE_PCM)) {
            if (wf->wBitsPerSample == 32) return kEncInt32;
            if (wf->wBitsPerSample == 16) return kEncInt16;
        }
    }
    return kEncUnknown;
}

static bool FormatsMatch(const WAVEFORMATEX* a, const WAVEFORMATEX* b) {
    return a && b
        && a->nChannels == b->nChannels
        && a->nSamplesPerSec == b->nSamplesPerSec
        && a->wBitsPerSample == b->wBitsPerSample
        && DetectEncoding(a) == DetectEncoding(b);
}

static void FillFallbackFormat(WAVEFORMATEXTENSIBLE* out) {
    std::memset(out, 0, sizeof(*out));
    out->Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
    out->Format.nChannels = 2;
    out->Format.nSamplesPerSec = 48000;
    out->Format.wBitsPerSample = 32;
    out->Format.nBlockAlign = 8;
    out->Format.nAvgBytesPerSec = 48000 * 8;
    out->Format.cbSize = 22;
    out->Samples.wValidBitsPerSample = 32;
    out->dwChannelMask = SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT;
    out->SubFormat = KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
}

static float ReadSampleAsFloat(const uint8_t* ptr, uint32_t enc) {
    switch (enc) {
        case kEncFloat32: { float v; std::memcpy(&v, ptr, 4); return v; }
        case kEncInt32:   { int32_t v; std::memcpy(&v, ptr, 4); return static_cast<float>(v) * (1.0f / 2147483648.0f); }
        case kEncInt16:   { int16_t v; std::memcpy(&v, ptr, 2); return static_cast<float>(v) * (1.0f / 32768.0f); }
        default:          return 0.0f;
    }
}

static void MixFloatIntoHostSample(uint8_t* dst, uint32_t hostEnc, float add) {
    switch (hostEnc) {
        case kEncFloat32: {
            float cur;
            std::memcpy(&cur, dst, 4);
            cur = std::max(-1.0f, std::min(1.0f, cur + add));
            std::memcpy(dst, &cur, 4);
            break;
        }
        case kEncInt32: {
            int32_t cur;
            std::memcpy(&cur, dst, 4);
            int64_t sum = static_cast<int64_t>(cur) + static_cast<int64_t>(add * 2147483647.0f);
            int32_t out = static_cast<int32_t>(std::max<int64_t>(INT32_MIN, std::min<int64_t>(INT32_MAX, sum)));
            std::memcpy(dst, &out, 4);
            break;
        }
        case kEncInt16: {
            int16_t cur;
            std::memcpy(&cur, dst, 2);
            int32_t sum = static_cast<int32_t>(cur) + static_cast<int32_t>(add * 32767.0f);
            int16_t out = static_cast<int16_t>(std::max<int32_t>(INT16_MIN, std::min<int32_t>(INT16_MAX, sum)));
            std::memcpy(dst, &out, 2);
            break;
        }
        default:
            break;
    }
}

static void MixFramesSameFormat(uint8_t* dst, const uint8_t* src, uint32_t frames, uint32_t channels, uint32_t enc) {
    const uint32_t samples = frames * channels;
    if (enc == kEncInt32) {
        auto* d = reinterpret_cast<int32_t*>(dst);
        const auto* s = reinterpret_cast<const int32_t*>(src);
        for (uint32_t i = 0; i < samples; ++i) {
            int64_t v = static_cast<int64_t>(d[i]) + static_cast<int64_t>(s[i]);
            d[i] = static_cast<int32_t>(std::max<int64_t>(INT32_MIN, std::min<int64_t>(INT32_MAX, v)));
        }
    } else if (enc == kEncFloat32) {
        auto* d = reinterpret_cast<float*>(dst);
        const auto* s = reinterpret_cast<const float*>(src);
        for (uint32_t i = 0; i < samples; ++i) {
            d[i] = std::max(-1.0f, std::min(1.0f, d[i] + s[i]));
        }
    } else if (enc == kEncInt16) {
        auto* d = reinterpret_cast<int16_t*>(dst);
        const auto* s = reinterpret_cast<const int16_t*>(src);
        for (uint32_t i = 0; i < samples; ++i) {
            int32_t v = static_cast<int32_t>(d[i]) + static_cast<int32_t>(s[i]);
            d[i] = static_cast<int16_t>(std::max<int32_t>(INT16_MIN, std::min<int32_t>(INT16_MAX, v)));
        }
    }
}

static void MixFromRingBuffer(uint8_t* dst, uint32_t numFrames, DWORD* flags) {
    if (!g_shm || numFrames == 0) return;
    if (g_shm->mixEnabled.load(std::memory_order_acquire) == 0) return;
    if (g_shm->sidecarReady.load(std::memory_order_acquire) == 0) return;

    const uint32_t hCh = g_shm->hostChannels;
    const uint32_t hEnc = g_shm->hostEncoding;
    const uint32_t hAlign = g_shm->hostBlockAlign;
    const uint32_t sCh = g_shm->sidecarChannels;
    const uint32_t sEnc = g_shm->sidecarEncoding;
    const uint32_t sAlign = g_shm->sidecarBlockAlign;
    if (hCh == 0 || hAlign == 0 || sCh == 0 || sAlign == 0 || sAlign > kMaxBlockAlign) return;

    uint64_t w = g_shm->writeFrame.load(std::memory_order_acquire);
    const uint32_t epoch = g_shm->mixEpoch.load(std::memory_order_acquire);
    if (epoch != g_mixObservedEpoch) {
        // Flush stale standby frames exclusively on the consumer thread to keep SPSC strictly single-writer.
        g_mixObservedEpoch = epoch;
        g_mixPrimed = false;
        g_shm->readFrame.store(w, std::memory_order_release);
        return;
    }

    uint64_t r = g_shm->readFrame.load(std::memory_order_relaxed);
    uint64_t avail = (w > r) ? (w - r) : 0;

    // Maintain a tight, fixed prime cushion (~4ms for sub-period callbacks, or 2x burst)
    // so scheduling jitter between Host and Sidecar never causes audible underrun clicks.
    const uint32_t ringLeadFrames = CalcRingLeadFrames(g_shm->hostSampleRate);
    const uint64_t targetLead = std::min<uint64_t>(1024ULL, std::max<uint64_t>(ringLeadFrames, static_cast<uint64_t>(numFrames) * 2ULL));
    if (!g_mixPrimed) {
        if (avail < targetLead) return;
        if (avail > targetLead * 2ULL) {
            r = w - targetLead;
            avail = targetLead;
        }
        g_mixPrimed = true;
    }

    if (avail < numFrames) {
        g_shm->mixUnderruns.fetch_add(1, std::memory_order_relaxed);
        if (avail == 0) {
            g_mixPrimed = false;
            return;
        }
    }

    const uint64_t maxQueued = std::max<uint64_t>(targetLead * 3ULL, static_cast<uint64_t>(numFrames) * 4ULL);
    if (avail > maxQueued) {
        r = w - targetLead;
        avail = targetLead;
        g_shm->mixOverruns.fetch_add(1, std::memory_order_relaxed);
    }

    const uint32_t toMix = static_cast<uint32_t>(std::min<uint64_t>(avail, numFrames));
    if (toMix == 0) return;

    if (flags && (*flags & AUDCLNT_BUFFERFLAGS_SILENT)) {
        std::memset(dst, 0, static_cast<size_t>(numFrames) * hAlign);
        *flags &= ~static_cast<DWORD>(AUDCLNT_BUFFERFLAGS_SILENT);
    }

    const bool fastPath = (hCh == sCh && hEnc == sEnc && hAlign == sAlign);
    uint32_t done = 0;
    while (done < toMix) {
        const uint32_t ringIdx = static_cast<uint32_t>((r + done) & kRingMask);
        const uint32_t chunk = std::min<uint32_t>(toMix - done, kRingCapacityFrames - ringIdx);
        const uint8_t* src = g_shm->ringData + static_cast<size_t>(ringIdx) * sAlign;
        uint8_t* out = dst + static_cast<size_t>(done) * hAlign;
        if (fastPath) {
            MixFramesSameFormat(out, src, chunk, hCh, hEnc);
        } else {
            const uint32_t hStep = hAlign / hCh;
            const uint32_t sStep = sAlign / sCh;
            const uint32_t chMin = std::min(hCh, sCh);
            for (uint32_t f = 0; f < chunk; ++f) {
                const uint8_t* sf = src + static_cast<size_t>(f) * sAlign;
                uint8_t* df = out + static_cast<size_t>(f) * hAlign;
                for (uint32_t c = 0; c < chMin; ++c) {
                    MixFloatIntoHostSample(df + c * hStep, hEnc, ReadSampleAsFloat(sf + c * sStep, sEnc));
                }
            }
        }
        done += chunk;
    }

    g_shm->readFrame.store(r + toMix, std::memory_order_release);
}

static void WriteToRingBuffer(const uint8_t* src, uint32_t numFrames, bool silent) {
    if (!g_shm || numFrames == 0) return;
    if (g_shm->mixEnabled.load(std::memory_order_acquire) == 0) return;

    const uint32_t sAlign = g_shm->sidecarBlockAlign;
    if (sAlign == 0 || sAlign > kMaxBlockAlign) return;

    uint64_t w = g_shm->writeFrame.load(std::memory_order_relaxed);
    uint64_t r = g_shm->readFrame.load(std::memory_order_acquire);
    if (w - r + numFrames > kRingCapacityFrames) return;

    uint32_t done = 0;
    while (done < numFrames) {
        const uint32_t ringIdx = static_cast<uint32_t>((w + done) & kRingMask);
        const uint32_t chunk = std::min<uint32_t>(numFrames - done, kRingCapacityFrames - ringIdx);
        uint8_t* dst = g_shm->ringData + static_cast<size_t>(ringIdx) * sAlign;
        if (silent || !src) {
            std::memset(dst, 0, static_cast<size_t>(chunk) * sAlign);
        } else {
            std::memcpy(dst, src + static_cast<size_t>(done) * sAlign, static_cast<size_t>(chunk) * sAlign);
        }
        done += chunk;
    }

    g_shm->writeFrame.store(w + numFrames, std::memory_order_release);
}

// ==================== Minimal COM reference-counting bases ====================

template <typename Iface>
class ComObject : public Iface {
public:
    virtual ~ComObject() = default;

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (IsEqualIID(riid, __uuidof(IUnknown)) || IsEqualIID(riid, __uuidof(Iface))) {
            *ppv = static_cast<Iface*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(_ref.fetch_add(1) + 1); }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = static_cast<ULONG>(_ref.fetch_sub(1) - 1);
        if (r == 0) delete this;
        return r;
    }

private:
    std::atomic<LONG> _ref{1};
};

template <typename Iface, bool DelegateQI = false>
class ComWrapper : public ComObject<Iface> {
public:
    explicit ComWrapper(Iface* real) : _real(real) {
        if (_real) _real->AddRef();
    }
    ~ComWrapper() override {
        if (_real) _real->Release();
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        HRESULT hr = ComObject<Iface>::QueryInterface(riid, ppv);
        if (SUCCEEDED(hr) || !DelegateQI || !ppv) return hr;
        return _real ? _real->QueryInterface(riid, ppv) : E_NOINTERFACE;
    }

protected:
    Iface* _real;
};

// ==================== Host-side thin COM wrappers ====================

class HostAudioRenderClient final : public ComWrapper<IAudioRenderClient, true> {
public:
    using ComWrapper::ComWrapper;
    ~HostAudioRenderClient() override {
        delete[] _delayBuf;
        delete[] _scratch;
    }

    HRESULT STDMETHODCALLTYPE GetBuffer(UINT32 NumFramesRequested, BYTE** ppData) override {
        HRESULT hr = _real->GetBuffer(NumFramesRequested, ppData);
        if (SUCCEEDED(hr) && ppData) {
            _lastBuf = *ppData;
            _lastFrames = NumFramesRequested;
        } else {
            _lastBuf = nullptr;
            _lastFrames = 0;
        }
        return hr;
    }

    HRESULT STDMETHODCALLTYPE ReleaseBuffer(UINT32 NumFramesWritten, DWORD dwFlags) override {
        BoostAudioThreadOnce(_renderThreadBoosted);
        if (_lastBuf && NumFramesWritten > 0 && NumFramesWritten <= _lastFrames) {
            // Delay Host PCM by Sidecar's ring lead before mixing so unsplit, split 1P, and split 2P match latency.
            DelayHostFrames(_lastBuf, NumFramesWritten, &dwFlags);
            MixFromRingBuffer(_lastBuf, NumFramesWritten, &dwFlags);
        }
        _lastBuf = nullptr;
        _lastFrames = 0;

        HRESULT hr = _real->ReleaseBuffer(NumFramesWritten, dwFlags);
        if (SUCCEEDED(hr) && g_shm) {
            if (NumFramesWritten > 0) {
                g_shm->hostLastBurstFrames.store(NumFramesWritten, std::memory_order_relaxed);
            }
            g_shm->hostFrameClock.fetch_add(NumFramesWritten, std::memory_order_release);
            g_shm->hostCallbacks.fetch_add(1, std::memory_order_relaxed);
            if (g_tickEvent && g_shm->sidecarNeedsTick.load(std::memory_order_relaxed) != 0) {
                SetEvent(g_tickEvent);
            }
        }
        return hr;
    }

private:
    void DelayHostFrames(uint8_t* buf, uint32_t numFrames, DWORD* flags) {
        if (!g_shm || !buf || numFrames == 0) return;
        const uint32_t blockAlign = g_shm->hostBlockAlign;
        const uint32_t sampleRate = g_shm->hostSampleRate;
        if (blockAlign == 0 || sampleRate == 0) return;

        const uint32_t delayFrames = CalcRingLeadFrames(sampleRate);
        const uint32_t resetEpoch = g_hostDelayResetEpoch.load(std::memory_order_acquire);
        if (!_delayBuf || _delayFrames != delayFrames || _delayBlockAlign != blockAlign) {
            delete[] _delayBuf;
            delete[] _scratch;
            const size_t bytes = static_cast<size_t>(delayFrames) * blockAlign;
            _delayBuf = new uint8_t[bytes]();
            _scratch = new uint8_t[bytes]();
            _delayFrames = delayFrames;
            _delayBlockAlign = blockAlign;
            _silentTailFrames = delayFrames;
            _observedDelayResetEpoch = resetEpoch;
        } else if (resetEpoch != _observedDelayResetEpoch) {
            _observedDelayResetEpoch = resetEpoch;
            std::memset(_delayBuf, 0, static_cast<size_t>(delayFrames) * blockAlign);
            _silentTailFrames = delayFrames;
        }

        const bool inputSilent = (flags && (*flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0);
        if (inputSilent && _silentTailFrames >= delayFrames) return;

        const size_t align = blockAlign;
        const size_t delayBytes = static_cast<size_t>(delayFrames) * align;
        if (numFrames >= delayFrames) {
            const size_t shiftBytes = static_cast<size_t>(numFrames - delayFrames) * align;
            if (inputSilent) {
                std::memset(_scratch, 0, delayBytes);
                std::memset(buf + delayBytes, 0, shiftBytes);
            } else {
                std::memcpy(_scratch, buf + shiftBytes, delayBytes);
                std::memmove(buf + delayBytes, buf, shiftBytes);
            }
            std::memcpy(buf, _delayBuf, delayBytes);
            std::memcpy(_delayBuf, _scratch, delayBytes);
        } else {
            const size_t numBytes = static_cast<size_t>(numFrames) * align;
            const size_t remainBytes = static_cast<size_t>(delayFrames - numFrames) * align;
            if (inputSilent) {
                std::memset(_scratch, 0, numBytes);
            } else {
                std::memcpy(_scratch, buf, numBytes);
            }
            std::memcpy(buf, _delayBuf, numBytes);
            std::memmove(_delayBuf, _delayBuf + numBytes, remainBytes);
            std::memcpy(_delayBuf + remainBytes, _scratch, numBytes);
        }

        if (flags) *flags &= ~static_cast<DWORD>(AUDCLNT_BUFFERFLAGS_SILENT);
        _silentTailFrames = inputSilent ? std::min<uint32_t>(delayFrames, _silentTailFrames + numFrames) : 0u;
    }

    std::atomic<bool> _renderThreadBoosted{false};
    BYTE* _lastBuf = nullptr;
    UINT32 _lastFrames = 0;
    uint8_t* _delayBuf = nullptr;
    uint8_t* _scratch = nullptr;
    uint32_t _delayFrames = 0;
    uint32_t _delayBlockAlign = 0;
    uint32_t _silentTailFrames = 0;
    uint32_t _observedDelayResetEpoch = 0;
};

class HostAudioClient final : public ComWrapper<IAudioClient> {
public:
    HostAudioClient(IAudioClient* real, IMMDevice* parentDevice, DWORD clsCtx)
        : ComWrapper(real), _parentDevice(parentDevice), _clsCtx(clsCtx) {
        if (_parentDevice) _parentDevice->AddRef();
    }
    ~HostAudioClient() override {
        if (_parentDevice) _parentDevice->Release();
    }

    HRESULT STDMETHODCALLTYPE Initialize(
        AUDCLNT_SHAREMODE ShareMode,
        DWORD StreamFlags,
        REFERENCE_TIME hnsBufferDuration,
        REFERENCE_TIME hnsPeriodicity,
        const WAVEFORMATEX* pFormat,
        LPCGUID AudioSessionGuid) override
    {
        if (ShareMode == AUDCLNT_SHAREMODE_SHARED) {
            IAudioClient2* ac2 = nullptr;
            if (SUCCEEDED(_real->QueryInterface(__uuidof(IAudioClient2), reinterpret_cast<void**>(&ac2))) && ac2) {
                AudioClientProperties props{};
                props.cbSize = sizeof(props);
                props.bIsOffload = FALSE;
                props.eCategory = AudioCategory_GameEffects;
                props.Options = AUDCLNT_STREAMOPTIONS_RAW;
                ac2->SetClientProperties(&props);
                ac2->Release();
            }
        }

        REFERENCE_TIME defP = 0, minP = 0;
        _real->GetDevicePeriod(&defP, &minP);

        HRESULT hr = E_FAIL;
        REFERENCE_TIME usedBuf = hnsBufferDuration;
        REFERENCE_TIME usedPeriod = hnsPeriodicity;
        uint32_t pollTuned = 0;
        if (!TryInitLowLatencyExclusive(ShareMode, StreamFlags, hnsBufferDuration, hnsPeriodicity, pFormat, AudioSessionGuid,
                defP, minP, hr, usedBuf, usedPeriod, pollTuned)) {
            hr = _real->Initialize(ShareMode, StreamFlags, hnsBufferDuration, hnsPeriodicity, pFormat, AudioSessionGuid);
        }

        if (SUCCEEDED(hr) && g_shm && pFormat) {
            UINT32 sharedMinFrames = 0;
            IAudioClient3* ac3 = nullptr;
            if (SUCCEEDED(_real->QueryInterface(__uuidof(IAudioClient3), reinterpret_cast<void**>(&ac3))) && ac3) {
                WAVEFORMATEX* mixFmt = nullptr;
                if (SUCCEEDED(_real->GetMixFormat(&mixFmt)) && mixFmt) {
                    UINT32 defF = 0, fundF = 0, minF = 0, maxF = 0;
                    if (SUCCEEDED(ac3->GetSharedModeEnginePeriod(mixFmt, &defF, &fundF, &minF, &maxF))) {
                        sharedMinFrames = minF;
                    }
                    CoTaskMemFree(mixFmt);
                }
                ac3->Release();
            }

            UINT32 bufFrames = 0;
            _real->GetBufferSize(&bufFrames);
            if (defP <= 0 || minP <= 0) {
                _real->GetDevicePeriod(&defP, &minP);
            }

            auto hnsToFrames = [pFormat](REFERENCE_TIME hns) -> uint32_t {
                if (hns <= 0 || pFormat->nSamplesPerSec == 0) return 0u;
                return static_cast<uint32_t>((static_cast<uint64_t>(hns) * pFormat->nSamplesPerSec + 5000000ULL) / 10000000ULL);
            };

            REFERENCE_TIME effPeriod = usedPeriod > 0 ? usedPeriod : (ShareMode == AUDCLNT_SHAREMODE_EXCLUSIVE ? (usedBuf > 0 ? usedBuf : minP) : defP);
            if (effPeriod <= 0) effPeriod = 100000;

            uint32_t pFrames = hnsToFrames(effPeriod);
            if (pFrames == 0) pFrames = bufFrames > 0 ? bufFrames : 480;
            if (bufFrames > 0 && pFrames > bufFrames) pFrames = bufFrames;

            g_shm->hostShareMode.store(ShareMode == AUDCLNT_SHAREMODE_EXCLUSIVE ? 1u : 0u, std::memory_order_relaxed);
            g_shm->hostChannels = pFormat->nChannels;
            g_shm->hostSampleRate = pFormat->nSamplesPerSec;
            g_shm->hostBitsPerSample = pFormat->wBitsPerSample;
            g_shm->hostBlockAlign = pFormat->nBlockAlign;
            g_shm->hostEncoding = static_cast<uint32_t>(DetectEncoding(pFormat));
            g_shm->hostBufferFrames = bufFrames;
            g_shm->hostPeriodFrames = pFrames;
            g_shm->hostPeriodHns = effPeriod;
            g_shm->hostStreamFlags = StreamFlags;
            g_shm->hostSharedMinPeriodFrames = sharedMinFrames;
            g_shm->hostDefPeriodFrames = hnsToFrames(defP);
            g_shm->hostMinPeriodFrames = hnsToFrames(minP);
            g_shm->hostPollTuned = pollTuned;
            uint32_t fmtBytes = static_cast<uint32_t>(sizeof(WAVEFORMATEX) + pFormat->cbSize);
            if (fmtBytes > sizeof(g_shm->hostFormatRaw)) fmtBytes = sizeof(g_shm->hostFormatRaw);
            g_shm->hostFormatBytes = fmtBytes;
            std::memcpy(g_shm->hostFormatRaw, pFormat, fmtBytes);
            g_shm->hostReady.store(1u, std::memory_order_release);
        }
        return hr;
    }

    HRESULT STDMETHODCALLTYPE GetBufferSize(UINT32* pNumBufferFrames) override { return _real->GetBufferSize(pNumBufferFrames); }
    HRESULT STDMETHODCALLTYPE GetStreamLatency(REFERENCE_TIME* phnsLatency) override { return _real->GetStreamLatency(phnsLatency); }
    HRESULT STDMETHODCALLTYPE GetCurrentPadding(UINT32* pNumPaddingFrames) override { return _real->GetCurrentPadding(pNumPaddingFrames); }
    HRESULT STDMETHODCALLTYPE IsFormatSupported(AUDCLNT_SHAREMODE ShareMode, const WAVEFORMATEX* pFormat, WAVEFORMATEX** ppClosestMatch) override {
        return _real->IsFormatSupported(ShareMode, pFormat, ppClosestMatch);
    }
    HRESULT STDMETHODCALLTYPE GetMixFormat(WAVEFORMATEX** ppDeviceFormat) override { return _real->GetMixFormat(ppDeviceFormat); }
    HRESULT STDMETHODCALLTYPE GetDevicePeriod(REFERENCE_TIME* phnsDefaultDevicePeriod, REFERENCE_TIME* phnsMinimumDevicePeriod) override {
        return _real->GetDevicePeriod(phnsDefaultDevicePeriod, phnsMinimumDevicePeriod);
    }
    HRESULT STDMETHODCALLTYPE Start() override { return _real->Start(); }
    HRESULT STDMETHODCALLTYPE Stop() override { return _real->Stop(); }
    HRESULT STDMETHODCALLTYPE Reset() override {
        HRESULT hr = _real->Reset();
        if (SUCCEEDED(hr)) {
            g_hostDelayResetEpoch.fetch_add(1u, std::memory_order_release);
        }
        return hr;
    }
    HRESULT STDMETHODCALLTYPE SetEventHandle(HANDLE eventHandle) override { return _real->SetEventHandle(eventHandle); }

    HRESULT STDMETHODCALLTYPE GetService(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        HRESULT hr = _real->GetService(riid, ppv);
        if (SUCCEEDED(hr) && IsEqualIID(riid, __uuidof(IAudioRenderClient)) && *ppv) {
            auto* realRender = static_cast<IAudioRenderClient*>(*ppv);
            *ppv = static_cast<IAudioRenderClient*>(new HostAudioRenderClient(realRender));
            realRender->Release();
        }
        return hr;
    }

private:
    // Shrink Exclusive Timer-Driven polling buffers (e.g. CRI's default 16ms/period=0) toward 4ms period / 8ms buffer.
    bool TryInitLowLatencyExclusive(
        AUDCLNT_SHAREMODE shareMode,
        DWORD streamFlags,
        REFERENCE_TIME origBuf,
        REFERENCE_TIME origPer,
        const WAVEFORMATEX* pFormat,
        LPCGUID audioSessionGuid,
        REFERENCE_TIME defP,
        REFERENCE_TIME minP,
        HRESULT& outHr,
        REFERENCE_TIME& outBuf,
        REFERENCE_TIME& outPer,
        uint32_t& outPollTuned)
    {
        if (shareMode != AUDCLNT_SHAREMODE_EXCLUSIVE || streamFlags != 0 || origPer != 0) return false;
        if (!pFormat || pFormat->nSamplesPerSec == 0 || defP <= 0 || minP <= 0) return false;

        constexpr REFERENCE_TIME kTargetPollPeriodHns = 40000; // 4.0ms
        const REFERENCE_TIME targetPer = std::max<REFERENCE_TIME>(kTargetPollPeriodHns, minP);
        if (targetPer >= defP) return false;

        REFERENCE_TIME tryBuf = targetPer * 2;
        REFERENCE_TIME tryPer = targetPer;
        HRESULT hr = _real->Initialize(shareMode, streamFlags, tryBuf, tryPer, pFormat, audioSessionGuid);

        if (hr == AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED) {
            UINT32 alignedFrames = 0;
            if (SUCCEEDED(_real->GetBufferSize(&alignedFrames)) && alignedFrames > 0) {
                const REFERENCE_TIME alignedBuf = static_cast<REFERENCE_TIME>(
                    (10000000ULL * alignedFrames + pFormat->nSamplesPerSec / 2u) / pFormat->nSamplesPerSec);
                if (alignedBuf > 0 && (origBuf <= 0 || alignedBuf < origBuf) && RefreshClient()) {
                    tryBuf = alignedBuf;
                    tryPer = std::min<REFERENCE_TIME>(targetPer, alignedBuf);
                    hr = _real->Initialize(shareMode, streamFlags, tryBuf, tryPer, pFormat, audioSessionGuid);
                    if (hr == AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED && targetPer < alignedBuf && RefreshClient()) {
                        tryPer = alignedBuf;
                        hr = _real->Initialize(shareMode, streamFlags, tryBuf, tryPer, pFormat, audioSessionGuid);
                    }
                }
            }
        }

        if (SUCCEEDED(hr)) {
            outHr = hr;
            outBuf = tryBuf;
            outPer = tryPer;
            outPollTuned = 1u;
            return true;
        }

        // Restore a clean IAudioClient before lossless fallback to CRI's original parameters.
        RefreshClient();
        outPollTuned = 2u;
        outBuf = origBuf;
        outPer = origPer;
        outHr = _real->Initialize(shareMode, streamFlags, origBuf, origPer, pFormat, audioSessionGuid);
        return true;
    }

    bool RefreshClient() {
        if (!_parentDevice) return false;
        IAudioClient* fresh = nullptr;
        HRESULT hr = _parentDevice->Activate(__uuidof(IAudioClient), _clsCtx, nullptr, reinterpret_cast<void**>(&fresh));
        if (SUCCEEDED(hr) && fresh != nullptr) {
            _real->Release();
            _real = fresh;
            return true;
        }
        if (fresh) fresh->Release();
        return false;
    }

    IMMDevice* _parentDevice;
    DWORD _clsCtx;
};

class HostDevice final : public ComWrapper<IMMDevice, true> {
public:
    using ComWrapper::ComWrapper;

    HRESULT STDMETHODCALLTYPE Activate(REFIID iid, DWORD dwClsCtx, PROPVARIANT* pActivationParams, void** ppInterface) override {
        if (!ppInterface) return E_POINTER;
        HRESULT hr = _real->Activate(iid, dwClsCtx, pActivationParams, ppInterface);
        if (SUCCEEDED(hr) && IsEqualIID(iid, __uuidof(IAudioClient)) && *ppInterface) {
            auto* realClient = static_cast<IAudioClient*>(*ppInterface);
            // Pass the underlying real IMMDevice* (_real), never `this`, to avoid recursive wrapping.
            *ppInterface = static_cast<IAudioClient*>(new HostAudioClient(realClient, _real, dwClsCtx));
            realClient->Release();
        }
        return hr;
    }

    HRESULT STDMETHODCALLTYPE OpenPropertyStore(DWORD stgmAccess, IPropertyStore** ppProperties) override {
        return _real->OpenPropertyStore(stgmAccess, ppProperties);
    }
    HRESULT STDMETHODCALLTYPE GetId(LPWSTR* ppstrId) override { return _real->GetId(ppstrId); }
    HRESULT STDMETHODCALLTYPE GetState(DWORD* pdwState) override { return _real->GetState(pdwState); }
};

class HostDeviceCollection final : public ComWrapper<IMMDeviceCollection> {
public:
    using ComWrapper::ComWrapper;

    HRESULT STDMETHODCALLTYPE GetCount(UINT* pcDevices) override { return _real->GetCount(pcDevices); }
    HRESULT STDMETHODCALLTYPE Item(UINT nDevice, IMMDevice** ppDevice) override {
        if (!ppDevice) return E_POINTER;
        HRESULT hr = _real->Item(nDevice, ppDevice);
        if (SUCCEEDED(hr) && *ppDevice) {
            auto* realDev = *ppDevice;
            *ppDevice = static_cast<IMMDevice*>(new HostDevice(realDev));
            realDev->Release();
        }
        return hr;
    }
};

class HostDeviceEnumerator final : public ComWrapper<IMMDeviceEnumerator, true> {
public:
    using ComWrapper::ComWrapper;

    HRESULT STDMETHODCALLTYPE EnumAudioEndpoints(EDataFlow dataFlow, DWORD dwStateMask, IMMDeviceCollection** ppDevices) override {
        if (!ppDevices) return E_POINTER;
        HRESULT hr = _real->EnumAudioEndpoints(dataFlow, dwStateMask, ppDevices);
        if (SUCCEEDED(hr) && dataFlow == eRender && *ppDevices) {
            auto* realCol = *ppDevices;
            *ppDevices = static_cast<IMMDeviceCollection*>(new HostDeviceCollection(realCol));
            realCol->Release();
        }
        return hr;
    }
    HRESULT STDMETHODCALLTYPE GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, IMMDevice** ppEndpoint) override {
        if (!ppEndpoint) return E_POINTER;
        HRESULT hr = _real->GetDefaultAudioEndpoint(dataFlow, role, ppEndpoint);
        if (SUCCEEDED(hr) && dataFlow == eRender && *ppEndpoint) {
            auto* realDev = *ppEndpoint;
            *ppEndpoint = static_cast<IMMDevice*>(new HostDevice(realDev));
            realDev->Release();
        }
        return hr;
    }
    HRESULT STDMETHODCALLTYPE GetDevice(LPCWSTR pwstrId, IMMDevice** ppDevice) override {
        if (!ppDevice) return E_POINTER;
        HRESULT hr = _real->GetDevice(pwstrId, ppDevice);
        if (SUCCEEDED(hr) && *ppDevice) {
            auto* realDev = *ppDevice;
            *ppDevice = static_cast<IMMDevice*>(new HostDevice(realDev));
            realDev->Release();
        }
        return hr;
    }
    HRESULT STDMETHODCALLTYPE RegisterEndpointNotificationCallback(IMMNotificationClient* pClient) override {
        return _real->RegisterEndpointNotificationCallback(pClient);
    }
    HRESULT STDMETHODCALLTYPE UnregisterEndpointNotificationCallback(IMMNotificationClient* pClient) override {
        return _real->UnregisterEndpointNotificationCallback(pClient);
    }
};

// ==================== Sidecar-side virtual WASAPI COM objects ====================

class VirtualAudioClient;

class VirtualAudioClock final : public ComObject<IAudioClock> {
public:
    VirtualAudioClock(VirtualAudioClient* owner, uint64_t freq);
    ~VirtualAudioClock() override;

    HRESULT STDMETHODCALLTYPE GetFrequency(UINT64* pu64Frequency) override {
        if (!pu64Frequency) return E_POINTER;
        *pu64Frequency = _freq;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetPosition(UINT64* pu64Position, UINT64* pu64QPCPosition) override;
    HRESULT STDMETHODCALLTYPE GetCharacteristics(DWORD* pdwCharacteristics) override {
        if (!pdwCharacteristics) return E_POINTER;
        *pdwCharacteristics = AUDIOCLOCK_CHARACTERISTIC_FIXED_FREQ;
        return S_OK;
    }

private:
    VirtualAudioClient* _owner;
    uint64_t _freq;
};

class VirtualSimpleAudioVolume final : public ComObject<ISimpleAudioVolume> {
public:
    HRESULT STDMETHODCALLTYPE SetMasterVolume(float fLevel, LPCGUID) override { _vol = fLevel; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetMasterVolume(float* pfLevel) override { if (!pfLevel) return E_POINTER; *pfLevel = _vol; return S_OK; }
    HRESULT STDMETHODCALLTYPE SetMute(const BOOL bMute, LPCGUID) override { _mute = bMute; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetMute(BOOL* pbMute) override { if (!pbMute) return E_POINTER; *pbMute = _mute; return S_OK; }

private:
    float _vol = 1.0f;
    BOOL _mute = FALSE;
};

class VirtualAudioClient final : public ComObject<IAudioClient> {
public:
    ~VirtualAudioClient() override {
        StopClockThread();
        delete[] _staging;
        _staging = nullptr;
    }

    HRESULT STDMETHODCALLTYPE Initialize(
        AUDCLNT_SHAREMODE ShareMode,
        DWORD StreamFlags,
        REFERENCE_TIME hnsBufferDuration,
        REFERENCE_TIME hnsPeriodicity,
        const WAVEFORMATEX* pFormat,
        LPCGUID) override
    {
        if (!pFormat || pFormat->nChannels == 0 || pFormat->nSamplesPerSec == 0 || pFormat->nBlockAlign == 0)
            return E_INVALIDARG;
        if (_initialized) return AUDCLNT_E_ALREADY_INITIALIZED;

        _shareMode = ShareMode;
        _eventDriven = (StreamFlags & AUDCLNT_STREAMFLAGS_EVENTCALLBACK) != 0;
        _channels = pFormat->nChannels;
        _sampleRate = pFormat->nSamplesPerSec;
        _blockAlign = pFormat->nBlockAlign;
        _encoding = static_cast<uint32_t>(DetectEncoding(pFormat));

        const uint32_t ringLeadFrames = CalcRingLeadFrames(_sampleRate);
        if (g_shm && g_shm->hostReady.load(std::memory_order_acquire) != 0 && g_shm->hostPeriodFrames > 0) {
            _periodHns = g_shm->hostPeriodHns;
            _periodFrames = g_shm->hostPeriodFrames;
            // Sidecar disables Win11 timer throttling (Sleep(1) wakes every ~2ms), so Timer-Driven mode
            // reports the exact physical pipeline depth (hostBufferFrames + 4ms ring lead) to keep
            // CRI Atom's audio-visual clock aligned with the speaker output.
            _bufferFrames = _eventDriven
                ? (ShareMode == AUDCLNT_SHAREMODE_EXCLUSIVE
                    ? g_shm->hostBufferFrames
                    : std::max<uint32_t>(g_shm->hostBufferFrames, _periodFrames * 2u))
                : (g_shm->hostBufferFrames + ringLeadFrames);
        } else {
            _periodHns = hnsPeriodicity > 0 ? hnsPeriodicity : (hnsBufferDuration > 0 ? hnsBufferDuration : 100000);
            _periodFrames = static_cast<uint32_t>((static_cast<uint64_t>(_periodHns) * _sampleRate + 5000000ULL) / 10000000ULL);
            if (_periodFrames == 0) _periodFrames = 480;
            _bufferFrames = _eventDriven ? (_periodFrames * 2u) : (_periodFrames + ringLeadFrames);
        }
        if (_bufferFrames < _periodFrames) _bufferFrames = _periodFrames;

        _staging = new uint8_t[static_cast<size_t>(_bufferFrames) * _blockAlign]();
        _writtenFrames.store(0, std::memory_order_relaxed);
        _baseHostClock = 0;
        _pausedElapsed = 0;
        _hasClockBase = false;
        QueryPerformanceFrequency(&_qpcFreq);

        if (g_shm) {
            g_shm->sidecarChannels = _channels;
            g_shm->sidecarSampleRate = _sampleRate;
            g_shm->sidecarBitsPerSample = pFormat->wBitsPerSample;
            g_shm->sidecarBlockAlign = _blockAlign;
            g_shm->sidecarEncoding = _encoding;
            g_shm->sidecarReady.store(1u, std::memory_order_release);
        }

        _initialized = true;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetBufferSize(UINT32* pNumBufferFrames) override {
        if (!pNumBufferFrames) return E_POINTER;
        if (!_initialized) return AUDCLNT_E_NOT_INITIALIZED;
        *pNumBufferFrames = _bufferFrames;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetStreamLatency(REFERENCE_TIME* phnsLatency) override {
        if (!phnsLatency) return E_POINTER;
        if (!_initialized) return AUDCLNT_E_NOT_INITIALIZED;
        *phnsLatency = _periodHns;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetCurrentPadding(UINT32* pNumPaddingFrames) override {
        if (!pNumPaddingFrames) return E_POINTER;
        if (!_initialized) return AUDCLNT_E_NOT_INITIALIZED;
        *pNumPaddingFrames = ComputeCurrentPadding();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE IsFormatSupported(AUDCLNT_SHAREMODE ShareMode, const WAVEFORMATEX* pFormat, WAVEFORMATEX** ppClosestMatch) override {
        if (!pFormat) return E_POINTER;
        if (ppClosestMatch) *ppClosestMatch = nullptr;

        WAVEFORMATEXTENSIBLE hostFmt{};
        const WAVEFORMATEX* target = GetTargetFormat(&hostFmt);
        if (FormatsMatch(pFormat, target)) return S_OK;

        if (ShareMode == AUDCLNT_SHAREMODE_SHARED && ppClosestMatch) {
            uint32_t bytes = static_cast<uint32_t>(sizeof(WAVEFORMATEX) + target->cbSize);
            auto* copy = static_cast<WAVEFORMATEX*>(CoTaskMemAlloc(bytes));
            if (!copy) return E_OUTOFMEMORY;
            std::memcpy(copy, target, bytes);
            *ppClosestMatch = copy;
            return S_FALSE;
        }
        if (DetectEncoding(pFormat) != kEncUnknown && pFormat->nSamplesPerSec == target->nSamplesPerSec)
            return S_OK;
        return AUDCLNT_E_UNSUPPORTED_FORMAT;
    }

    HRESULT STDMETHODCALLTYPE GetMixFormat(WAVEFORMATEX** ppDeviceFormat) override {
        if (!ppDeviceFormat) return E_POINTER;
        WAVEFORMATEXTENSIBLE hostFmt{};
        const WAVEFORMATEX* target = GetTargetFormat(&hostFmt);
        uint32_t bytes = static_cast<uint32_t>(sizeof(WAVEFORMATEX) + target->cbSize);
        auto* copy = static_cast<WAVEFORMATEX*>(CoTaskMemAlloc(bytes));
        if (!copy) return E_OUTOFMEMORY;
        std::memcpy(copy, target, bytes);
        *ppDeviceFormat = copy;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetDevicePeriod(REFERENCE_TIME* phnsDefaultDevicePeriod, REFERENCE_TIME* phnsMinimumDevicePeriod) override {
        REFERENCE_TIME p = (g_shm && g_shm->hostReady.load(std::memory_order_acquire) != 0 && g_shm->hostPeriodHns > 0)
            ? g_shm->hostPeriodHns : 100000;
        if (phnsDefaultDevicePeriod) *phnsDefaultDevicePeriod = p;
        if (phnsMinimumDevicePeriod) *phnsMinimumDevicePeriod = p;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Start() override {
        if (!_initialized) return AUDCLNT_E_NOT_INITIALIZED;
        if (_running.exchange(true)) return AUDCLNT_E_NOT_STOPPED;
        CaptureClockBase();
        if (_eventDriven) {
            if (g_shm) g_shm->sidecarNeedsTick.store(1u, std::memory_order_release);
            _clockThread = CreateThread(nullptr, 0, &VirtualAudioClient::ClockThreadProc, this, 0, nullptr);
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Stop() override {
        if (!_initialized) return AUDCLNT_E_NOT_INITIALIZED;
        _pausedElapsed = GetElapsedFrames();
        StopClockThread();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Reset() override {
        if (!_initialized) return AUDCLNT_E_NOT_INITIALIZED;
        if (_running.load()) return AUDCLNT_E_NOT_STOPPED;
        _writtenFrames.store(0, std::memory_order_release);
        _pausedElapsed = 0;
        _hasClockBase = false;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE SetEventHandle(HANDLE eventHandle) override {
        if (!eventHandle) return E_INVALIDARG;
        _criEvent = eventHandle;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetService(REFIID riid, void** ppv) override;

    uint64_t GetPlayedBytesNow() { return GetElapsedFrames() * _blockAlign; }

    HRESULT RenderGetBuffer(UINT32 numFrames, BYTE** ppData) {
        if (!ppData) return E_POINTER;
        if (!_initialized || !_staging) return AUDCLNT_E_NOT_INITIALIZED;
        if (numFrames > _bufferFrames) return AUDCLNT_E_BUFFER_TOO_LARGE;
        *ppData = _staging;
        return S_OK;
    }

    HRESULT RenderReleaseBuffer(UINT32 numFrames, DWORD flags) {
        if (!_initialized) return AUDCLNT_E_NOT_INITIALIZED;
        BoostAudioThreadOnce(_renderThreadBoosted);
        if (numFrames > 0) {
            bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
            WriteToRingBuffer(_staging, numFrames, silent);
            _writtenFrames.fetch_add(numFrames, std::memory_order_release);
            if (g_shm) {
                g_shm->sidecarFrameClock.fetch_add(numFrames, std::memory_order_relaxed);
                g_shm->sidecarCallbacks.fetch_add(1, std::memory_order_relaxed);
            }
        }
        return S_OK;
    }

private:
    void CaptureClockBase() {
        if (g_shm && g_shm->hostReady.load(std::memory_order_acquire) != 0) {
            uint64_t h = g_shm->hostFrameClock.load(std::memory_order_acquire);
            _baseHostClock = (h >= _pausedElapsed) ? (h - _pausedElapsed) : 0;
            _useHostClock = true;
        } else {
            QueryPerformanceCounter(&_baseQpc);
            _useHostClock = false;
        }
        _hasClockBase = true;
    }

    uint64_t GetElapsedFrames() {
        if (!_hasClockBase) return _pausedElapsed;
        if (_useHostClock && g_shm) {
            uint64_t h = g_shm->hostFrameClock.load(std::memory_order_acquire);
            return (h >= _baseHostClock) ? (h - _baseHostClock) : 0;
        }
        if (_qpcFreq.QuadPart > 0) {
            LARGE_INTEGER now{};
            QueryPerformanceCounter(&now);
            double sec = static_cast<double>(now.QuadPart - _baseQpc.QuadPart) / static_cast<double>(_qpcFreq.QuadPart);
            return _pausedElapsed + static_cast<uint64_t>(sec > 0.0 ? sec * static_cast<double>(_sampleRate) : 0.0);
        }
        return _pausedElapsed;
    }

    UINT32 ComputeCurrentPadding() {
        if (!_running.load(std::memory_order_acquire)) {
            uint64_t w = _writtenFrames.load(std::memory_order_acquire);
            return static_cast<UINT32>(std::min<uint64_t>(w, _bufferFrames));
        }
        uint64_t elapsed = GetElapsedFrames();
        uint64_t written = _writtenFrames.load(std::memory_order_acquire);
        if (elapsed >= written) {
            const uint64_t maxCatchup = static_cast<uint64_t>(_sampleRate) / 10ULL; // 100ms
            if (elapsed - written > maxCatchup) {
                _writtenFrames.store(elapsed, std::memory_order_release);
            }
            return 0;
        }
        return static_cast<UINT32>(std::min<uint64_t>(written - elapsed, _bufferFrames));
    }

    const WAVEFORMATEX* GetTargetFormat(WAVEFORMATEXTENSIBLE* fallback) const {
        if (g_shm && g_shm->hostReady.load(std::memory_order_acquire) != 0 && g_shm->hostFormatBytes >= sizeof(WAVEFORMATEX)) {
            return reinterpret_cast<const WAVEFORMATEX*>(g_shm->hostFormatRaw);
        }
        FillFallbackFormat(fallback);
        return &fallback->Format;
    }

    void StopClockThread() {
        _running.store(false, std::memory_order_release);
        if (_eventDriven && g_shm) {
            g_shm->sidecarNeedsTick.store(0u, std::memory_order_release);
        }
        if (_clockThread) {
            WaitForSingleObject(_clockThread, 500);
            CloseHandle(_clockThread);
            _clockThread = nullptr;
        }
    }

    static DWORD WINAPI ClockThreadProc(LPVOID param) {
        auto* self = static_cast<VirtualAudioClient*>(param);
        DWORD taskIdx = 0;
        HANDLE avrt = AvSetMmThreadCharacteristicsA("Pro Audio", &taskIdx);
        if (self->_criEvent) SetEvent(self->_criEvent);

        const DWORD fallbackMs = std::max<DWORD>(4, static_cast<DWORD>((self->_periodHns + 9999) / 10000));
        uint64_t lastSignaledElapsed = self->GetElapsedFrames();
        while (self->_running.load(std::memory_order_acquire)) {
            if (g_tickEvent) WaitForSingleObject(g_tickEvent, fallbackMs + 4);
            else Sleep(fallbackMs);
            if (!self->_running.load(std::memory_order_acquire)) break;

            uint64_t elapsed = self->GetElapsedFrames();
            uint32_t step = self->_periodFrames;
            if (self->_shareMode == AUDCLNT_SHAREMODE_SHARED && g_shm) {
                uint32_t hb = g_shm->hostLastBurstFrames.load(std::memory_order_relaxed);
                if (hb >= 64u && hb < step) step = hb;
            }
            if (elapsed >= lastSignaledElapsed + step) {
                lastSignaledElapsed = elapsed;
                if (self->_criEvent) SetEvent(self->_criEvent);
            }
        }

        if (avrt) AvRevertMmThreadCharacteristics(avrt);
        return 0;
    }

    bool _initialized = false;
    AUDCLNT_SHAREMODE _shareMode = AUDCLNT_SHAREMODE_SHARED;
    bool _eventDriven = false;
    uint32_t _channels = 2;
    uint32_t _sampleRate = 48000;
    uint32_t _blockAlign = 8;
    uint32_t _encoding = kEncFloat32;
    uint32_t _bufferFrames = 960;
    uint32_t _periodFrames = 480;
    REFERENCE_TIME _periodHns = 100000;
    uint8_t* _staging = nullptr;
    HANDLE _criEvent = nullptr;
    HANDLE _clockThread = nullptr;
    std::atomic<bool> _running{false};
    std::atomic<bool> _renderThreadBoosted{false};
    std::atomic<uint64_t> _writtenFrames{0};
    uint64_t _baseHostClock = 0;
    uint64_t _pausedElapsed = 0;
    bool _hasClockBase = false;
    bool _useHostClock = false;
    LARGE_INTEGER _qpcFreq{};
    LARGE_INTEGER _baseQpc{};
};

class VirtualAudioRenderClient final : public ComObject<IAudioRenderClient> {
public:
    explicit VirtualAudioRenderClient(VirtualAudioClient* owner) : _owner(owner) {
        if (_owner) _owner->AddRef();
    }
    ~VirtualAudioRenderClient() override {
        if (_owner) _owner->Release();
    }

    HRESULT STDMETHODCALLTYPE GetBuffer(UINT32 NumFramesRequested, BYTE** ppData) override {
        return _owner->RenderGetBuffer(NumFramesRequested, ppData);
    }
    HRESULT STDMETHODCALLTYPE ReleaseBuffer(UINT32 NumFramesWritten, DWORD dwFlags) override {
        return _owner->RenderReleaseBuffer(NumFramesWritten, dwFlags);
    }

private:
    VirtualAudioClient* _owner;
};

VirtualAudioClock::VirtualAudioClock(VirtualAudioClient* owner, uint64_t freq)
    : _owner(owner), _freq(freq) {
    if (_owner) _owner->AddRef();
}

VirtualAudioClock::~VirtualAudioClock() {
    if (_owner) _owner->Release();
}

HRESULT STDMETHODCALLTYPE VirtualAudioClock::GetPosition(UINT64* pu64Position, UINT64* pu64QPCPosition) {
    if (!pu64Position) return E_POINTER;
    *pu64Position = _owner ? _owner->GetPlayedBytesNow() : 0;
    if (pu64QPCPosition) {
        LARGE_INTEGER qpc{}, freq{};
        QueryPerformanceCounter(&qpc);
        QueryPerformanceFrequency(&freq);
        *pu64QPCPosition = freq.QuadPart > 0
            ? static_cast<UINT64>((static_cast<double>(qpc.QuadPart) / static_cast<double>(freq.QuadPart)) * 10000000.0)
            : 0;
    }
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VirtualAudioClient::GetService(REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    if (!_initialized) return AUDCLNT_E_NOT_INITIALIZED;
    if (IsEqualIID(riid, __uuidof(IAudioRenderClient))) {
        *ppv = static_cast<IAudioRenderClient*>(new VirtualAudioRenderClient(this));
        return S_OK;
    }
    if (IsEqualIID(riid, __uuidof(IAudioClock))) {
        *ppv = static_cast<IAudioClock*>(new VirtualAudioClock(this, static_cast<uint64_t>(_sampleRate) * _blockAlign));
        return S_OK;
    }
    if (IsEqualIID(riid, __uuidof(ISimpleAudioVolume))) {
        *ppv = static_cast<ISimpleAudioVolume*>(new VirtualSimpleAudioVolume());
        return S_OK;
    }
    *ppv = nullptr;
    return E_NOINTERFACE;
}

class VirtualPropertyStore final : public ComObject<IPropertyStore> {
public:
    HRESULT STDMETHODCALLTYPE GetCount(DWORD* cProps) override {
        if (!cProps) return E_POINTER;
        *cProps = 1;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetAt(DWORD iProp, PROPERTYKEY* pkey) override {
        if (!pkey) return E_POINTER;
        if (iProp != 0) return E_INVALIDARG;
        *pkey = PKEY_Device_FriendlyName;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetValue(REFPROPERTYKEY key, PROPVARIANT* pv) override {
        if (!pv) return E_POINTER;
        PropVariantInit(pv);
        if (IsEqualPropertyKey(key, PKEY_Device_FriendlyName)) {
            static constexpr wchar_t kName[] = L"SinmaiDualSide Virtual Audio";
            auto* s = static_cast<wchar_t*>(CoTaskMemAlloc(sizeof(kName)));
            if (!s) return E_OUTOFMEMORY;
            std::memcpy(s, kName, sizeof(kName));
            pv->vt = VT_LPWSTR;
            pv->pwszVal = s;
            return S_OK;
        }
        if (IsEqualPropertyKey(key, PKEY_AudioEngine_DeviceFormat) && g_shm && g_shm->hostReady.load(std::memory_order_acquire) != 0 && g_shm->hostFormatBytes > 0) {
            auto* b = static_cast<BYTE*>(CoTaskMemAlloc(g_shm->hostFormatBytes));
            if (!b) return E_OUTOFMEMORY;
            std::memcpy(b, g_shm->hostFormatRaw, g_shm->hostFormatBytes);
            pv->vt = VT_BLOB;
            pv->blob.cbSize = g_shm->hostFormatBytes;
            pv->blob.pBlobData = b;
            return S_OK;
        }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetValue(REFPROPERTYKEY, REFPROPVARIANT) override { return E_ACCESSDENIED; }
    HRESULT STDMETHODCALLTYPE Commit() override { return E_ACCESSDENIED; }
};

class VirtualDevice final : public ComObject<IMMDevice> {
public:
    HRESULT STDMETHODCALLTYPE Activate(REFIID iid, DWORD, PROPVARIANT*, void** ppInterface) override {
        if (!ppInterface) return E_POINTER;
        if (IsEqualIID(iid, __uuidof(IAudioClient))) {
            *ppInterface = static_cast<IAudioClient*>(new VirtualAudioClient());
            return S_OK;
        }
        *ppInterface = nullptr;
        return E_NOINTERFACE;
    }
    HRESULT STDMETHODCALLTYPE OpenPropertyStore(DWORD, IPropertyStore** ppProperties) override {
        if (!ppProperties) return E_POINTER;
        *ppProperties = static_cast<IPropertyStore*>(new VirtualPropertyStore());
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetId(LPWSTR* ppstrId) override {
        if (!ppstrId) return E_POINTER;
        static constexpr wchar_t kId[] = L"{0.0.0.00000000}.{sinmai-dualside-virtual-audio}";
        auto* s = static_cast<wchar_t*>(CoTaskMemAlloc(sizeof(kId)));
        if (!s) return E_OUTOFMEMORY;
        std::memcpy(s, kId, sizeof(kId));
        *ppstrId = s;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetState(DWORD* pdwState) override {
        if (!pdwState) return E_POINTER;
        *pdwState = DEVICE_STATE_ACTIVE;
        return S_OK;
    }
};

class VirtualDeviceCollection final : public ComObject<IMMDeviceCollection> {
public:
    HRESULT STDMETHODCALLTYPE GetCount(UINT* pcDevices) override {
        if (!pcDevices) return E_POINTER;
        *pcDevices = 1;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Item(UINT nDevice, IMMDevice** ppDevice) override {
        if (!ppDevice) return E_POINTER;
        if (nDevice != 0) return E_INVALIDARG;
        *ppDevice = static_cast<IMMDevice*>(new VirtualDevice());
        return S_OK;
    }
};

class VirtualDeviceEnumerator final : public ComObject<IMMDeviceEnumerator> {
public:
    HRESULT STDMETHODCALLTYPE EnumAudioEndpoints(EDataFlow dataFlow, DWORD, IMMDeviceCollection** ppDevices) override {
        if (!ppDevices) return E_POINTER;
        if (dataFlow == eCapture) {
            *ppDevices = nullptr;
            return E_NOTIMPL;
        }
        *ppDevices = static_cast<IMMDeviceCollection*>(new VirtualDeviceCollection());
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole, IMMDevice** ppEndpoint) override {
        if (!ppEndpoint) return E_POINTER;
        if (dataFlow == eCapture) return E_NOTFOUND;
        *ppEndpoint = static_cast<IMMDevice*>(new VirtualDevice());
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetDevice(LPCWSTR, IMMDevice** ppDevice) override {
        if (!ppDevice) return E_POINTER;
        *ppDevice = static_cast<IMMDevice*>(new VirtualDevice());
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE RegisterEndpointNotificationCallback(IMMNotificationClient*) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE UnregisterEndpointNotificationCallback(IMMNotificationClient*) override { return S_OK; }
};

// ==================== IAT Hook on cri_ware_unity.dll!ole32.CoCreateInstance ====================

static HRESULT WINAPI HookedCoCreateInstance(REFCLSID rclsid, LPUNKNOWN pUnkOuter, DWORD dwClsContext, REFIID riid, LPVOID* ppv) {
    if (IsEqualCLSID(rclsid, __uuidof(MMDeviceEnumerator)) && IsEqualIID(riid, __uuidof(IMMDeviceEnumerator)) && ppv) {
        if (!g_isHost) {
            *ppv = static_cast<IMMDeviceEnumerator*>(new VirtualDeviceEnumerator());
            return S_OK;
        }
        HRESULT hr = g_origCoCreateInstance(rclsid, pUnkOuter, dwClsContext, riid, ppv);
        if (SUCCEEDED(hr) && *ppv) {
            auto* realEnum = static_cast<IMMDeviceEnumerator*>(*ppv);
            *ppv = static_cast<IMMDeviceEnumerator*>(new HostDeviceEnumerator(realEnum));
            realEnum->Release();
        }
        return hr;
    }
    return g_origCoCreateInstance(rclsid, pUnkOuter, dwClsContext, riid, ppv);
}

static bool PatchModuleIat(HMODULE mod, const char* targetDll, const char* targetFunc, void* replacement, void** outOrig, void*** outSlot) {
    if (!mod) return false;
    auto* base = reinterpret_cast<uint8_t*>(mod);
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return false;
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return false;
    const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (dir.VirtualAddress == 0) return false;

    const auto* desc = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress);
    for (; desc->Name != 0; ++desc) {
        if (_stricmp(reinterpret_cast<const char*>(base + desc->Name), targetDll) != 0) continue;

        auto* origThunk = reinterpret_cast<const IMAGE_THUNK_DATA*>(base + (desc->OriginalFirstThunk ? desc->OriginalFirstThunk : desc->FirstThunk));
        auto* iatThunk = reinterpret_cast<IMAGE_THUNK_DATA*>(base + desc->FirstThunk);
        for (; origThunk->u1.AddressOfData != 0; ++origThunk, ++iatThunk) {
            if (IMAGE_SNAP_BY_ORDINAL(origThunk->u1.Ordinal)) continue;
            const auto* imp = reinterpret_cast<const IMAGE_IMPORT_BY_NAME*>(base + origThunk->u1.AddressOfData);
            if (std::strcmp(reinterpret_cast<const char*>(imp->Name), targetFunc) != 0) continue;

            void** slot = reinterpret_cast<void**>(&iatThunk->u1.Function);
            DWORD oldProt = 0;
            if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &oldProt)) return false;
            *outOrig = *slot;
            *outSlot = slot;
            *slot = replacement;
            DWORD dummy = 0;
            VirtualProtect(slot, sizeof(void*), oldProt, &dummy);
            return true;
        }
    }
    return false;
}

} // namespace

extern "C" {

__declspec(dllexport) int __cdecl AudioBridge_Init(int isHost, int port) {
    if (g_initialized) return g_hookInstalled ? 1 : 0;
    g_isHost = (isHost != 0);
    if (!g_isHost) {
        ConfigureRealtimeProcessTimer();
    }

    wchar_t shmName[128]{};
    wchar_t evtName[128]{};
    std::swprintf(shmName, 128, L"Local\\SinmaiDualSide.AudioBridge.%d", port);
    std::swprintf(evtName, 128, L"Local\\SinmaiDualSide.AudioTick.%d", port);

    if (g_isHost) {
        g_shmHandle = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(SharedAudioHeader), shmName);
    } else {
        g_shmHandle = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, shmName);
        if (!g_shmHandle)
            g_shmHandle = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(SharedAudioHeader), shmName);
    }
    if (!g_shmHandle) {
        CleanupInitFailure();
        return -1;
    }

    g_shm = static_cast<SharedAudioHeader*>(MapViewOfFile(g_shmHandle, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(SharedAudioHeader)));
    if (!g_shm) {
        CleanupInitFailure();
        return -2;
    }

    if (g_isHost) {
        std::memset(g_shm, 0, sizeof(SharedAudioHeader));
        g_shm->magic = kShmMagic;
        g_shm->version = kShmVersion;
        g_mixObservedEpoch = 0;
        g_mixPrimed = false;
    } else if (g_shm->magic != 0 && (g_shm->magic != kShmMagic || g_shm->version != kShmVersion)) {
        CleanupInitFailure();
        return -5;
    }

    g_tickEvent = CreateEventW(nullptr, FALSE, FALSE, evtName);

    HMODULE criMod = GetModuleHandleW(L"cri_ware_unity.dll");
    if (!criMod) criMod = LoadLibraryW(L"Sinmai_Data\\Plugins\\cri_ware_unity.dll");
    if (!criMod) {
        CleanupInitFailure();
        return -3;
    }

    void* orig = nullptr;
    void** slot = nullptr;
    if (!PatchModuleIat(criMod, "ole32.dll", "CoCreateInstance", reinterpret_cast<void*>(&HookedCoCreateInstance), &orig, &slot)) {
        CleanupInitFailure();
        return -4;
    }
    g_origCoCreateInstance = reinterpret_cast<CoCreateInstanceFn>(orig);
    g_iatSlot = slot;
    g_hookInstalled = true;
    g_initialized = true;
    return 1;
}

__declspec(dllexport) void __cdecl AudioBridge_SetMixEnabled(int enabled) {
    if (!g_shm) return;
    if (enabled != 0) {
        g_shm->mixEpoch.fetch_add(1u, std::memory_order_release);
        g_shm->mixEnabled.store(1u, std::memory_order_release);
    } else {
        g_shm->mixEnabled.store(0u, std::memory_order_release);
    }
}

__declspec(dllexport) int __cdecl AudioBridge_GetStatus(AudioBridgeStatus* outStatus) {
    if (!outStatus) return 0;
    std::memset(outStatus, 0, sizeof(*outStatus));
    outStatus->initialized = g_initialized ? 1 : 0;
    outStatus->hookInstalled = g_hookInstalled ? 1 : 0;
    if (g_shm) {
        outStatus->hostReady = static_cast<int32_t>(g_shm->hostReady.load(std::memory_order_acquire));
        outStatus->isExclusive = static_cast<int32_t>(g_shm->hostShareMode.load(std::memory_order_acquire));
        outStatus->channels = g_shm->hostChannels;
        outStatus->sampleRate = g_shm->hostSampleRate;
        outStatus->bitsPerSample = g_shm->hostBitsPerSample;
        outStatus->encoding = g_shm->hostEncoding;
        outStatus->bufferFrames = g_shm->hostBufferFrames;
        outStatus->periodFrames = g_shm->hostPeriodFrames;
        outStatus->hostStreamFlags = g_shm->hostStreamFlags;
        outStatus->sidecarChannels = g_shm->sidecarChannels;
        outStatus->sidecarSampleRate = g_shm->sidecarSampleRate;
        outStatus->sidecarBitsPerSample = g_shm->sidecarBitsPerSample;
        outStatus->sidecarEncoding = g_shm->sidecarEncoding;
        outStatus->sharedMinPeriodFrames = g_shm->hostSharedMinPeriodFrames;
        outStatus->hostFrameClock = g_shm->hostFrameClock.load(std::memory_order_relaxed);
        outStatus->sidecarFrameClock = g_shm->sidecarFrameClock.load(std::memory_order_relaxed);
        outStatus->hostCallbacks = g_shm->hostCallbacks.load(std::memory_order_relaxed);
        outStatus->sidecarCallbacks = g_shm->sidecarCallbacks.load(std::memory_order_relaxed);
        outStatus->mixUnderruns = g_shm->mixUnderruns.load(std::memory_order_relaxed);
        outStatus->mixOverruns = g_shm->mixOverruns.load(std::memory_order_relaxed);
        outStatus->hostDefPeriodFrames = g_shm->hostDefPeriodFrames;
        outStatus->hostMinPeriodFrames = g_shm->hostMinPeriodFrames;
        outStatus->hostPollTuned = g_shm->hostPollTuned;
    }
    return 1;
}

__declspec(dllexport) void __cdecl AudioBridge_Shutdown() {
    if (g_shm) {
        if (g_isHost) {
            g_shm->mixEnabled.store(0u, std::memory_order_release);
        } else {
            g_shm->sidecarReady.store(0u, std::memory_order_release);
            g_shm->sidecarNeedsTick.store(0u, std::memory_order_release);
        }
    }
    if (g_iatSlot && g_origCoCreateInstance) {
        DWORD oldProt = 0;
        if (VirtualProtect(g_iatSlot, sizeof(void*), PAGE_READWRITE, &oldProt)) {
            *g_iatSlot = reinterpret_cast<void*>(g_origCoCreateInstance);
            DWORD dummy = 0;
            VirtualProtect(g_iatSlot, sizeof(void*), oldProt, &dummy);
        }
        g_iatSlot = nullptr;
    }
    if (g_timerPeriodRaised) {
        timeEndPeriod(1);
        g_timerPeriodRaised = false;
    }
    // Intentionally keep g_shm / g_tickEvent mapped until OS process teardown because CRI's native
    // audio thread can still be executing ReleaseBuffer() during OnApplicationQuit().
    g_hookInstalled = false;
    g_initialized = false;
}

} // extern "C"
