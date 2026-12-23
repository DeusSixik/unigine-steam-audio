#define RAKE_AUDIO_EXPORTS
#include "rake_audio.h"
#include "miniaudio.h"
#include "phonon.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace {

constexpr int kMaxSources = 128;
constexpr float kReverbSeconds = 2.0f;  // longest echo any quality level may use
constexpr int kReverbOrder = 1;
constexpr int kReverbChannels = (kReverbOrder + 1) * (kReverbOrder + 1);
constexpr float kSimulationInterval = 0.1f;  // seconds between the starts of two echo and path simulations

constexpr int kMaxPathSources = 16;  // the nearest ones that play
constexpr int kPathOrder = 3;        // sharpness of the direction a path comes from
constexpr int kPathChannels = (kPathOrder + 1) * (kPathOrder + 1);
constexpr float kPathSmoothing = 0.25f;  // per block: paths are found anew only 10 times a second
constexpr float kPathVisRange = 30.0f;   // longest straight piece of a path, metres
constexpr float kPathRange = 150.0f;     // longest path, metres

struct ReverbQuality {
    int rays, bounces;
    float seconds;
};
// Bounces matter more than rays: in a 4 m room sound hits a wall every 2-3 m, so 16 bounces are only 0.1 s of echo.
constexpr ReverbQuality kReverbQuality[] = {{1024, 32, 1.0f}, {2048, 64, 1.5f}, {4096, 128, kReverbSeconds}};

constexpr int kTailBlocks = 2;  // silent blocks fed after a sound ends; cutting the HRTF tail would click

struct Clip {
    std::vector<float> samples;
    int channels = 1;
    int64_t frames = 0;
};

// Lock-free hand-over of the latest value from one writer thread to one reader thread.
template <class T>
class TripleBuffer {
    static constexpr int kFresh = 4;
    T buffers_[3]{};
    std::atomic<int> middle_{1};
    int write_ = 0, read_ = 2;

public:
    void publish(const T& value) {
        buffers_[write_] = value;
        write_ = middle_.exchange(write_ | kFresh, std::memory_order_acq_rel) & 3;
    }
    const T& latest() {
        if (middle_.load(std::memory_order_relaxed) & kFresh)
            read_ = middle_.exchange(read_, std::memory_order_acq_rel) & 3;
        return buffers_[read_];
    }
};

// The way sound takes around obstacles to the listener. A copy: the simulator reuses its own memory.
struct PathParams {
    float eq[IPL_NUM_BANDS] = {1, 1, 1};
    float sh[kPathChannels] = {};
    float gain = 0.0f;
};

struct SourceParams {
    const Clip* clip = nullptr;
    uint32_t serial = 0;  // increases with every play()
    bool playing = false;
    bool loop = false;
    float volume = 1.0f;
    float reverb = 1.0f;
    IPLVector3 direction{0, 0, -1};
    IPLDirectEffectParams direct{};
    PathParams path;
};

struct Source {
    // Game thread.
    SourceParams params;
    IPLVector3 position{0, 0, 0};
    float minDistance = 1.0f;
    bool occlusion = true;
    float occlusionRadius = 0.5f;
    float pathVolume = 1.0f;
    float pathLoudness = 0.0f;
    uint32_t id = 0;  // never reused, unlike the slot
    bool destroying = false;
    IPLSource sim = nullptr;

    // Shared.
    TripleBuffer<SourceParams> shared;
    std::atomic<uint32_t> finishedSerial{0};

    // Audio thread.
    IPLBinauralEffect binaural = nullptr;
    IPLDirectEffect directEffect = nullptr;
    IPLPathEffect pathEffect = nullptr;
    PathParams path;  // smoothed
    bool pathRunning = false;
    bool starting = false;  // the first block: no fade-in, to keep the attack
    const Clip* clip = nullptr;
    uint32_t serial = 0;
    int64_t cursor = 0;
    float gain = 0.0f;
    float send = 0.0f;
    int tail = 0;
    bool active = false;
    bool draining = false;  // the sound is over, only the HRTF tail is left
};

enum SlotState { kFree, kLive, kRemoving, kReleased };

struct Slot {
    std::atomic<int> state{kFree};
    std::unique_ptr<Source> source;
};

// What the audio thread needs to turn the echo into stereo.
struct ReverbOutput {
    IPLCoordinateSpace3 listener{};
    float volume = 0.0f;
};

struct ReverbImpulse {
    IPLReflectionEffectParams params{};
    bool valid = false;
};

// The echo of the place where the listener stands, shared by all 3D sounds. It has its own simulator, so the
// direct one can be changed at any time while the slow echo simulation runs on the worker.
struct Reverb {
    // Game thread; touched only while the worker is idle.
    IPLSimulator simulator = nullptr;
    IPLSource source = nullptr;
    // Game thread.
    bool enabled = false;
    float volume = 1.0f;
    int quality = 1;

    std::atomic<float> lastMilliseconds{0.0f};

    // Shared with the audio thread.
    TripleBuffer<ReverbImpulse> impulse;
    TripleBuffer<ReverbOutput> output;

    // Audio thread.
    IPLReflectionEffect effect = nullptr;
    IPLAmbisonicsDecodeEffect decode = nullptr;
    std::vector<float> in, field, left, right;
    float gain = 0.0f;
    bool running = false;
};

// A box to fill with probes.
struct PathVolume {
    IPLMatrix4x4 box{};
    float spacing = 1.5f, height = 1.5f;
    bool used = false;
};

// Sound going around obstacles along probes baked at load time.
struct Paths {
    // Game thread; touched only while the worker is idle.
    IPLSimulator simulator = nullptr;
    IPLSource sources[kMaxPathSources] = {};
    IPLProbeBatch probes = nullptr;
    uint32_t assigned[kMaxPathSources] = {};  // id of the sound each simulated source stands for, 0 = none
    PathParams results[kMaxPathSources];      // written by the worker
    bool resultsReady = false;
    // Game thread.
    bool enabled = false;
    float volume = 1.0f;
    std::vector<PathVolume> volumes;
    bool dirty = false;
    std::vector<IPLVector3> positions;
    std::vector<float> radii;  // how far each probe works
    float bakeMilliseconds = 0.0f;

    std::atomic<float> lastMilliseconds{0.0f};

    // Shared with the audio thread.
    TripleBuffer<IPLCoordinateSpace3> listener;

    // Audio thread.
    IPLAmbisonicsDecodeEffect decode = nullptr;
    std::vector<float> one, field, left, right;
    int tail = 0;
};

// Runs the slow simulations. The game thread owns their data while busy is false.
struct Worker {
    std::thread thread;
    std::mutex mutex;
    std::condition_variable wake;
    bool requested = false, quit = false;  // guarded by mutex
    std::atomic<bool> busy{false};
    bool reverb = false, paths = false;    // what to run
    std::chrono::steady_clock::time_point lastRun{};
    int64_t lastRunFrame = -1;
};

enum MeshState { kMeshFree, kMeshAdding, kMeshInScene, kMeshRemoving };

struct MeshSlot {
    IPLStaticMesh mesh = nullptr;
    MeshState state = kMeshFree;
    bool movable = false;
};

struct Engine {
    int sampleRate = 0, frameSize = 0;
    IPLContext context = nullptr;
    IPLHRTF hrtf = nullptr;
    IPLScene scene = nullptr;
    IPLSimulator simulator = nullptr;
    IPLCoordinateSpace3 listener{};
    bool simulatorDirty = false, sceneDirty = false;
    float wallMuffling = 0.4f;
    int64_t renderedFrames = 0;  // only counted without a device
    Reverb reverb;
    Paths paths;
    Worker worker;
    uint32_t lastSourceId = 0;

    std::vector<std::unique_ptr<Clip>> clips;
    std::vector<MeshSlot> meshes;
    Slot slots[kMaxSources];

    // Audio thread.
    std::vector<float> monoData, wetData, leftData, rightData, block;
    int blockPos = 0;
    std::atomic<float> masterVolume{1.0f};

    ma_device device{};
    bool deviceReady = false;
};

std::unique_ptr<Engine> g;
std::string g_error;

int fail(const std::string& message) {
    g_error = message;
    return -1;
}

// Unigine (X right, Y forward, Z up) -> Steam Audio (X right, Y up, -Z forward). A pure rotation,
// so triangle winding is preserved.
IPLVector3 toIpl(const float v[3]) { return {v[0], v[2], -v[1]}; }

IPLVector3 cross(IPLVector3 a, IPLVector3 b) {
    return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
}

IPLVector3 normalized(IPLVector3 v, IPLVector3 fallback) {
    const float length = std::sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
    return length > 1e-6f ? IPLVector3{v.x / length, v.y / length, v.z / length} : fallback;
}

// ---------------------------------------------------------------- audio thread

// Copies the next frames of the clip, wrapping when looped. Returns the number of frames before the clip ended.
int readClip(Source& s, bool loop, int frames, float* left, float* right) {
    const Clip& clip = *s.clip;
    int done = 0;
    while (done < frames) {
        if (s.cursor >= clip.frames) {
            if (!loop) break;
            s.cursor = 0;
        }
        const int count = (int)std::min<int64_t>(frames - done, clip.frames - s.cursor);
        const float* in = clip.samples.data() + s.cursor * clip.channels;
        if (clip.channels == 1) {
            std::copy(in, in + count, left + done);
        } else {
            for (int i = 0; i < count; ++i) {
                left[done + i] = in[i * 2];
                right[done + i] = in[i * 2 + 1];
            }
        }
        s.cursor += count;
        done += count;
    }
    std::fill(left + done, left + frames, 0.0f);
    if (clip.channels == 2) std::fill(right + done, right + frames, 0.0f);
    return done;
}

void begin(Source& s, const SourceParams& p) {
    s.clip = p.clip;
    s.serial = p.serial;
    s.cursor = 0;
    s.gain = p.volume;  // no fade-in: keeps the attack of short sounds
    s.send = p.reverb;
    s.pathRunning = false;
    s.starting = true;
    s.active = true;
    s.draining = false;
}

// Adds the sound that comes around obstacles. in: mono, before distance and walls.
void mixPath(Engine& e, Source& s, const SourceParams& p, IPLAudioBuffer& in) {
    if (!s.pathRunning) {
        if (p.path.gain <= 0.0f) return;
        iplPathEffectReset(s.pathEffect);
        s.path = p.path;
        if (!s.starting) s.path.gain = 0.0f;  // the way has opened in the middle of the sound
        s.pathRunning = true;
    }
    const float before = s.path.gain;
    if (p.path.gain > 0.0f) {
        for (int i = 0; i < IPL_NUM_BANDS; ++i) s.path.eq[i] += (p.path.eq[i] - s.path.eq[i]) * kPathSmoothing;
        for (int i = 0; i < kPathChannels; ++i) s.path.sh[i] += (p.path.sh[i] - s.path.sh[i]) * kPathSmoothing;
    }  // otherwise the last path fades out
    s.path.gain += (p.path.gain - s.path.gain) * kPathSmoothing;
    if (s.path.gain < 1e-4f) {
        s.path.gain = 0.0f;
        s.pathRunning = false;
    }

    Paths& paths = e.paths;
    const int n = e.frameSize;
    float* onePtr[kPathChannels];
    for (int c = 0; c < kPathChannels; ++c) onePtr[c] = paths.one.data() + c * n;
    IPLAudioBuffer one{kPathChannels, n, onePtr};

    IPLPathEffectParams params{};
    std::copy(std::begin(s.path.eq), std::end(s.path.eq), params.eqCoeffs);
    params.shCoeffs = s.path.sh;
    params.order = kPathOrder;
    iplPathEffectApply(s.pathEffect, &params, &in, &one);

    const float step = (s.path.gain - before) / n;
    for (int c = 0; c < kPathChannels; ++c)
        for (int i = 0; i < n; ++i) paths.field[c * n + i] += onePtr[c][i] * (before + step * i);
    // The first channel carries the sound from all directions, scaled by 1/sqrt(4 pi).
    for (int i = 0; i < n; ++i) e.reverb.in[i] += onePtr[0][i] * 3.5449077f * (before + step * i) * p.reverb;
    paths.tail = kTailBlocks;
}

void mixSource(Engine& e, Source& s, bool removing) {
    const SourceParams& p = s.shared.latest();
    const bool wanted = p.playing && p.clip && !removing;
    const bool fresh = wanted && p.serial != s.serial;

    if (!s.active) {
        if (!fresh) return;
        iplBinauralEffectReset(s.binaural);
        iplDirectEffectReset(s.directEffect);
        begin(s, p);
    } else if (s.draining && fresh && p.clip->channels == s.clip->channels) {
        begin(s, p);  // the old tail rings out under the new sound
    }

    // Stopped or restarted: fade out over this block instead of cutting.
    const bool ending = !s.draining && (!wanted || p.serial != s.serial);
    const float target = ending || s.draining ? 0.0f : p.volume;
    const int n = e.frameSize;
    const float step = (target - s.gain) / n;

    float* mono = e.monoData.data();
    float* left = e.leftData.data();
    float* right = e.rightData.data();
    const bool spatial = s.clip->channels == 1;

    int got = 0;
    if (!s.draining) {
        got = spatial ? readClip(s, p.loop, n, mono, nullptr) : readClip(s, p.loop, n, left, right);
    } else if (spatial) {
        std::fill(mono, mono + n, 0.0f);
    } else {
        std::fill(left, left + n, 0.0f);
        std::fill(right, right + n, 0.0f);
    }
    if (spatial) {
        for (int i = 0; i < n; ++i) mono[i] *= s.gain + step * i;

        float* monoPtr[] = {mono};
        float* wetPtr[] = {e.wetData.data()};
        float* stereoPtr[] = {left, right};
        IPLAudioBuffer in{1, n, monoPtr}, wet{1, n, wetPtr}, out{2, n, stereoPtr};

        IPLDirectEffectParams direct = p.direct;
        iplDirectEffectApply(s.directEffect, &direct, &in, &wet);

        // Taken after distance and walls, so a sound outside does not fill the room at full volume.
        const float sendStep = (p.reverb - s.send) / n;
        for (int i = 0; i < n; ++i) e.reverb.in[i] += wetPtr[0][i] * (s.send + sendStep * i);
        s.send = p.reverb;
        mixPath(e, s, p, in);

        IPLBinauralEffectParams binaural{};
        binaural.direction = p.direction;
        binaural.interpolation = IPL_HRTFINTERPOLATION_BILINEAR;
        binaural.spatialBlend = 1.0f;
        binaural.hrtf = e.hrtf;
        iplBinauralEffectApply(s.binaural, &binaural, &wet, &out);
    } else {
        for (int i = 0; i < n; ++i) {
            const float gain = s.gain + step * i;
            left[i] *= gain;
            right[i] *= gain;
        }
    }
    s.gain = target;
    s.starting = false;

    for (int i = 0; i < n; ++i) {
        e.block[i * 2] += left[i];
        e.block[i * 2 + 1] += right[i];
    }
    if (s.draining) {
        if (--s.tail == 0) s.active = false;
    } else if (ending || got < n) {
        s.draining = true;
        s.tail = kTailBlocks;
        s.finishedSerial.store(s.serial, std::memory_order_release);
    }
}

void mixReverb(Engine& e) {
    Reverb& r = e.reverb;
    const ReverbImpulse& impulse = r.impulse.latest();
    const ReverbOutput& output = r.output.latest();
    if (!impulse.valid || (output.volume <= 0.0f && r.gain <= 0.0f)) {
        r.running = false;
        r.gain = 0.0f;
        return;
    }
    if (!r.running) {
        iplReflectionEffectReset(r.effect);
        iplAmbisonicsDecodeEffectReset(r.decode);
        r.running = true;
    }

    const int n = e.frameSize;
    float* inPtr[] = {r.in.data()};
    float* fieldPtr[kReverbChannels];
    for (int c = 0; c < kReverbChannels; ++c) fieldPtr[c] = r.field.data() + c * n;
    float* stereoPtr[] = {r.left.data(), r.right.data()};
    IPLAudioBuffer in{1, n, inPtr}, field{kReverbChannels, n, fieldPtr}, out{2, n, stereoPtr};

    IPLReflectionEffectParams params = impulse.params;
    iplReflectionEffectApply(r.effect, &params, &in, &field, nullptr);

    IPLAmbisonicsDecodeEffectParams decode{};
    decode.order = kReverbOrder;
    decode.hrtf = e.hrtf;
    decode.orientation = output.listener;
    decode.binaural = IPL_TRUE;
    iplAmbisonicsDecodeEffectApply(r.decode, &decode, &field, &out);

    const float step = (output.volume - r.gain) / n;
    for (int i = 0; i < n; ++i) {
        const float gain = r.gain + step * i;
        e.block[i * 2] += r.left[i] * gain;
        e.block[i * 2 + 1] += r.right[i] * gain;
    }
    r.gain = output.volume;
}

void mixPaths(Engine& e) {
    Paths& paths = e.paths;
    const IPLCoordinateSpace3& listener = paths.listener.latest();
    if (paths.tail == 0) return;
    if (--paths.tail == 0) {
        iplAmbisonicsDecodeEffectReset(paths.decode);
        return;
    }
    const int n = e.frameSize;
    float* fieldPtr[kPathChannels];
    for (int c = 0; c < kPathChannels; ++c) fieldPtr[c] = paths.field.data() + c * n;
    float* stereoPtr[] = {paths.left.data(), paths.right.data()};
    IPLAudioBuffer field{kPathChannels, n, fieldPtr}, out{2, n, stereoPtr};

    IPLAmbisonicsDecodeEffectParams decode{};
    decode.order = kPathOrder;
    decode.hrtf = e.hrtf;
    decode.orientation = listener;
    decode.binaural = IPL_TRUE;
    iplAmbisonicsDecodeEffectApply(paths.decode, &decode, &field, &out);
    for (int i = 0; i < n; ++i) {
        e.block[i * 2] += paths.left[i];
        e.block[i * 2 + 1] += paths.right[i];
    }
}

// Loud moments bend smoothly near the limit instead of being cut off with a crackle. Below 0.8 nothing changes.
float limited(float x) {
    constexpr float knee = 0.8f;
    const float size = std::abs(x);
    return size <= knee ? x : std::copysign(knee + (1.0f - knee) * std::tanh((size - knee) / (1.0f - knee)), x);
}

void mixBlock(Engine& e) {
    std::fill(e.block.begin(), e.block.end(), 0.0f);
    std::fill(e.reverb.in.begin(), e.reverb.in.end(), 0.0f);
    std::fill(e.paths.field.begin(), e.paths.field.end(), 0.0f);
    for (Slot& slot : e.slots) {
        const int state = slot.state.load(std::memory_order_acquire);
        if (state != kLive && state != kRemoving) continue;
        Source& s = *slot.source;
        mixSource(e, s, state == kRemoving);
        // Once released, this thread never touches the source again; ra_update frees it.
        if (state == kRemoving && !s.active) slot.state.store(kReleased, std::memory_order_release);
    }
    mixPaths(e);
    mixReverb(e);
    const float master = e.masterVolume.load(std::memory_order_relaxed);
    for (float& sample : e.block) sample = limited(sample * master);
}

// Steam Audio needs fixed-size blocks, the output may ask for any number of frames.
void render(Engine& e, float* out, int frames) {
    while (frames > 0) {
        if (e.blockPos == e.frameSize) {
            mixBlock(e);
            e.blockPos = 0;
        }
        const int count = std::min(frames, e.frameSize - e.blockPos);
        const float* from = e.block.data() + e.blockPos * 2;
        std::copy(from, from + count * 2, out);
        e.blockPos += count;
        out += count * 2;
        frames -= count;
    }
}

void deviceCallback(ma_device* device, void* out, const void*, ma_uint32 frames) {
    render(*(Engine*)device->pUserData, (float*)out, (int)frames);
}

// ---------------------------------------------------------------- slow simulations

void simulateReverb(Reverb& r) {
    const auto start = std::chrono::steady_clock::now();
    iplSimulatorRunReflections(r.simulator);
    IPLSimulationOutputs out{};
    iplSourceGetOutputs(r.source, IPL_SIMULATIONFLAGS_REFLECTIONS, &out);
    r.impulse.publish({out.reflections, true});
    r.lastMilliseconds = std::chrono::duration<float, std::milli>(std::chrono::steady_clock::now() - start).count();
}

void simulatePaths(Paths& paths) {
    const auto start = std::chrono::steady_clock::now();
    iplSimulatorRunPathing(paths.simulator);
    for (int i = 0; i < kMaxPathSources; ++i) {
        PathParams& result = paths.results[i];
        result = {};
        if (!paths.assigned[i]) continue;
        IPLSimulationOutputs out{};
        iplSourceGetOutputs(paths.sources[i], IPL_SIMULATIONFLAGS_PATHING, &out);
        if (!out.pathing.shCoeffs) continue;
        std::copy(std::begin(out.pathing.eqCoeffs), std::end(out.pathing.eqCoeffs), result.eq);
        std::copy(out.pathing.shCoeffs, out.pathing.shCoeffs + kPathChannels, result.sh);
        // Bends dull the sound; with the full physical loss the way around would be hardly louder than the wall.
        // (IPLPathEffectParams::normalizeEQ is meant for this but changes nothing in 4.8.1.)
        const float loudest = *std::max_element(std::begin(result.eq), std::end(result.eq));
        if (loudest > 0.0f)
            for (float& band : result.eq) band /= loudest;
        result.gain = result.sh[0] > 0.0f ? 1.0f : 0.0f;
        // Without probes near the source or the listener the simulator leaves its old answer here.
        std::fill(out.pathing.shCoeffs, out.pathing.shCoeffs + kPathChannels, 0.0f);
    }
    paths.lastMilliseconds = std::chrono::duration<float, std::milli>(std::chrono::steady_clock::now() - start).count();
}

void simulateSlow(Engine& e) {
    if (e.worker.paths) simulatePaths(e.paths);
    if (e.worker.reverb) simulateReverb(e.reverb);
}

void workerMain(Engine& e) {
    Worker& w = e.worker;
    for (;;) {
        {
            std::unique_lock<std::mutex> lock(w.mutex);
            w.wake.wait(lock, [&] { return w.requested || w.quit; });
            if (w.quit) return;
            w.requested = false;
        }
        simulateSlow(e);
        w.busy.store(false, std::memory_order_release);
    }
}

void stopWorker(Worker& w) {
    if (!w.thread.joinable()) return;
    {
        std::lock_guard<std::mutex> lock(w.mutex);
        w.quit = true;
    }
    w.wake.notify_one();
    w.thread.join();
}

// ---------------------------------------------------------------- game thread

Source* find(int id) {
    if (!g || id < 0 || id >= kMaxSources) return nullptr;
    Source* s = g->slots[id].source.get();
    return s && !s->destroying ? s : nullptr;
}

void releaseSource(Engine& e, Source& s) {
    if (s.sim) {
        iplSourceRemove(s.sim, e.simulator);
        iplSourceRelease(&s.sim);
        e.simulatorDirty = true;
    }
    if (s.binaural) iplBinauralEffectRelease(&s.binaural);
    if (s.directEffect) iplDirectEffectRelease(&s.directEffect);
    if (s.pathEffect) iplPathEffectRelease(&s.pathEffect);
}

IPLMaterial material(int index) {
    // Absorption (low, mid, high), scattering, transmission (low, mid, high).
    static const IPLMaterial table[RA_MATERIAL_COUNT] = {
        {{0.10f, 0.20f, 0.30f}, 0.05f, {0.100f, 0.050f, 0.030f}},  // generic
        {{0.11f, 0.07f, 0.06f}, 0.05f, {0.070f, 0.014f, 0.005f}},  // wood
        {{0.20f, 0.07f, 0.06f}, 0.05f, {0.200f, 0.025f, 0.010f}},  // metal
        {{0.05f, 0.07f, 0.08f}, 0.05f, {0.015f, 0.002f, 0.001f}},  // concrete
        {{0.13f, 0.20f, 0.24f}, 0.05f, {0.015f, 0.002f, 0.001f}},  // rock
        {{0.60f, 0.70f, 0.80f}, 0.05f, {0.031f, 0.012f, 0.008f}},  // ground
        {{0.06f, 0.03f, 0.02f}, 0.05f, {0.060f, 0.044f, 0.011f}},  // glass
    };
    return table[index >= 0 && index < RA_MATERIAL_COUNT ? index : 0];
}

int initSteamAudio(Engine& e) {
    IPLContextSettings contextSettings{};
    contextSettings.version = STEAMAUDIO_VERSION;
    contextSettings.simdLevel = IPL_SIMDLEVEL_AVX2;
    if (iplContextCreate(&contextSettings, &e.context) != IPL_STATUS_SUCCESS) return fail("iplContextCreate failed");

    IPLAudioSettings audio{e.sampleRate, e.frameSize};
    IPLHRTFSettings hrtf{};
    hrtf.type = IPL_HRTFTYPE_DEFAULT;
    hrtf.volume = 1.0f;
    if (iplHRTFCreate(e.context, &audio, &hrtf, &e.hrtf) != IPL_STATUS_SUCCESS) return fail("iplHRTFCreate failed");

    IPLSceneSettings scene{};
    scene.type = IPL_SCENETYPE_DEFAULT;
    if (iplSceneCreate(e.context, &scene, &e.scene) != IPL_STATUS_SUCCESS) return fail("iplSceneCreate failed");
    iplSceneCommit(e.scene);

    IPLSimulationSettings sim{};
    sim.flags = IPL_SIMULATIONFLAGS_DIRECT;
    sim.sceneType = IPL_SCENETYPE_DEFAULT;
    sim.maxNumOcclusionSamples = 32;
    sim.maxNumSources = kMaxSources;
    sim.numThreads = 1;
    sim.samplingRate = e.sampleRate;
    sim.frameSize = e.frameSize;
    if (iplSimulatorCreate(e.context, &sim, &e.simulator) != IPL_STATUS_SUCCESS) return fail("iplSimulatorCreate failed");
    iplSimulatorSetScene(e.simulator, e.scene);
    iplSimulatorCommit(e.simulator);
    return 0;
}

int initReverb(Engine& e) {
    Reverb& r = e.reverb;
    IPLSimulationSettings sim{};
    sim.flags = IPL_SIMULATIONFLAGS_REFLECTIONS;
    sim.sceneType = IPL_SCENETYPE_DEFAULT;
    sim.reflectionType = IPL_REFLECTIONEFFECTTYPE_CONVOLUTION;
    sim.maxNumRays = kReverbQuality[2].rays;
    sim.numDiffuseSamples = 32;
    sim.maxDuration = kReverbSeconds;
    sim.maxOrder = kReverbOrder;
    sim.maxNumSources = 1;
    sim.numThreads = 2;
    sim.samplingRate = e.sampleRate;
    sim.frameSize = e.frameSize;
    if (iplSimulatorCreate(e.context, &sim, &r.simulator) != IPL_STATUS_SUCCESS) return fail("cannot create echo simulator");
    IPLSourceSettings source{IPL_SIMULATIONFLAGS_REFLECTIONS};
    if (iplSourceCreate(r.simulator, &source, &r.source) != IPL_STATUS_SUCCESS) return fail("cannot create echo source");
    iplSimulatorSetScene(r.simulator, e.scene);
    iplSourceAdd(r.source, r.simulator);
    iplSimulatorCommit(r.simulator);

    IPLAudioSettings audio{e.sampleRate, e.frameSize};
    IPLReflectionEffectSettings effect{IPL_REFLECTIONEFFECTTYPE_CONVOLUTION, (int)(kReverbSeconds * e.sampleRate), kReverbChannels};
    if (iplReflectionEffectCreate(e.context, &audio, &effect, &r.effect) != IPL_STATUS_SUCCESS) return fail("cannot create echo effect");
    IPLAmbisonicsDecodeEffectSettings decode{};
    decode.speakerLayout.type = IPL_SPEAKERLAYOUTTYPE_STEREO;
    decode.hrtf = e.hrtf;
    decode.maxOrder = kReverbOrder;
    if (iplAmbisonicsDecodeEffectCreate(e.context, &audio, &decode, &r.decode) != IPL_STATUS_SUCCESS) return fail("cannot create echo decoder");

    r.in.resize(e.frameSize);
    r.field.resize(e.frameSize * kReverbChannels);
    r.left.resize(e.frameSize);
    r.right.resize(e.frameSize);
    return 0;
}

void releaseReverb(Reverb& r) {
    if (r.source) {
        iplSourceRemove(r.source, r.simulator);
        iplSourceRelease(&r.source);
    }
    if (r.effect) iplReflectionEffectRelease(&r.effect);
    if (r.decode) iplAmbisonicsDecodeEffectRelease(&r.decode);
    if (r.simulator) iplSimulatorRelease(&r.simulator);
}

int initPaths(Engine& e) {
    Paths& paths = e.paths;
    IPLSimulationSettings sim{};
    sim.flags = IPL_SIMULATIONFLAGS_PATHING;
    sim.sceneType = IPL_SCENETYPE_DEFAULT;
    sim.maxOrder = kPathOrder;
    sim.maxNumSources = kMaxPathSources;
    sim.numThreads = 1;
    sim.numVisSamples = 1;
    sim.samplingRate = e.sampleRate;
    sim.frameSize = e.frameSize;
    if (iplSimulatorCreate(e.context, &sim, &paths.simulator) != IPL_STATUS_SUCCESS) return fail("cannot create path simulator");
    iplSimulatorSetScene(paths.simulator, e.scene);
    IPLSourceSettings source{IPL_SIMULATIONFLAGS_PATHING};
    for (IPLSource& s : paths.sources) {
        if (iplSourceCreate(paths.simulator, &source, &s) != IPL_STATUS_SUCCESS) return fail("cannot create path source");
        iplSourceAdd(s, paths.simulator);
    }
    iplSimulatorCommit(paths.simulator);

    IPLAudioSettings audio{e.sampleRate, e.frameSize};
    IPLAmbisonicsDecodeEffectSettings decode{};
    decode.speakerLayout.type = IPL_SPEAKERLAYOUTTYPE_STEREO;
    decode.hrtf = e.hrtf;
    decode.maxOrder = kPathOrder;
    if (iplAmbisonicsDecodeEffectCreate(e.context, &audio, &decode, &paths.decode) != IPL_STATUS_SUCCESS) return fail("cannot create path decoder");
    paths.one.resize(e.frameSize * kPathChannels);
    paths.field.resize(e.frameSize * kPathChannels);
    paths.left.resize(e.frameSize);
    paths.right.resize(e.frameSize);
    return 0;
}

void releasePaths(Paths& paths) {
    for (IPLSource& s : paths.sources) {
        if (!s) continue;
        iplSourceRemove(s, paths.simulator);
        iplSourceRelease(&s);
    }
    if (paths.probes) {
        iplSimulatorRemoveProbeBatch(paths.simulator, paths.probes);
        iplProbeBatchRelease(&paths.probes);
    }
    if (paths.decode) iplAmbisonicsDecodeEffectRelease(&paths.decode);
    if (paths.simulator) iplSimulatorRelease(&paths.simulator);
}

void commitSimulators(Engine& e) {
    iplSceneCommit(e.scene);
    iplSimulatorCommit(e.reverb.simulator);
    iplSimulatorCommit(e.paths.simulator);
    e.simulatorDirty = true;
}

// Steam Audio forbids changing the scene during a simulation. The worker must be idle.
void commitScene(Engine& e) {
    for (MeshSlot& slot : e.meshes) {
        if (slot.state == kMeshAdding) {
            iplStaticMeshAdd(slot.mesh, e.scene);
            slot.state = kMeshInScene;
        } else if (slot.state == kMeshRemoving) {
            iplStaticMeshRemove(slot.mesh, e.scene);
            iplStaticMeshRelease(&slot.mesh);
            slot.state = kMeshFree;
        }
    }
    commitSimulators(e);
    e.sceneDirty = false;
}

IPLBakedDataIdentifier pathData() {
    IPLBakedDataIdentifier id{};
    id.type = IPL_BAKEDDATATYPE_PATHING;
    id.variation = IPL_BAKEDDATAVARIATION_DYNAMIC;
    return id;
}

// Places the probes and finds the paths between them. Doors are taken out for that: a path through a closed
// door has to be known to be used once it opens. The worker must be idle.
void bakePaths(Engine& e) {
    Paths& paths = e.paths;
    paths.dirty = false;
    const auto start = std::chrono::steady_clock::now();
    if (paths.probes) {
        iplSimulatorRemoveProbeBatch(paths.simulator, paths.probes);
        iplProbeBatchRelease(&paths.probes);
    }
    paths.positions.clear();
    paths.radii.clear();
    paths.resultsReady = false;

    for (MeshSlot& slot : e.meshes)
        if (slot.state == kMeshInScene && slot.movable) iplStaticMeshRemove(slot.mesh, e.scene);
    iplSceneCommit(e.scene);

    iplProbeBatchCreate(e.context, &paths.probes);
    for (const PathVolume& volume : paths.volumes) {
        if (!volume.used) continue;
        IPLProbeArray probes = nullptr;
        iplProbeArrayCreate(e.context, &probes);
        IPLProbeGenerationParams params{IPL_PROBEGENERATIONTYPE_UNIFORMFLOOR, volume.spacing, volume.height, volume.box};
        iplProbeArrayGenerateProbes(probes, e.scene, &params);
        const int count = iplProbeArrayGetNumProbes(probes);
        for (int i = 0; i < count; ++i) {
            const IPLSphere probe = iplProbeArrayGetProbe(probes, i);
            paths.positions.push_back(probe.center);
            paths.radii.push_back(probe.radius);
        }
        iplProbeBatchAddProbeArray(paths.probes, probes);
        iplProbeArrayRelease(&probes);
    }
    iplProbeBatchCommit(paths.probes);
    if (paths.positions.empty()) {
        iplProbeBatchRelease(&paths.probes);
    } else {
        IPLPathBakeParams bake{};
        bake.scene = e.scene;
        bake.probeBatch = paths.probes;
        bake.identifier = pathData();
        bake.numSamples = 1;
        bake.radius = 0.0f;
        bake.threshold = 0.1f;
        bake.visRange = kPathVisRange;
        bake.pathRange = kPathRange;
        bake.numThreads = std::max(1, (int)std::thread::hardware_concurrency() - 1);
        iplPathBakerBake(e.context, &bake, [](IPLfloat32, void*) {}, nullptr);  // crashes without a callback
        iplSimulatorAddProbeBatch(paths.simulator, paths.probes);
    }

    for (MeshSlot& slot : e.meshes)
        if (slot.state == kMeshInScene && slot.movable) iplStaticMeshAdd(slot.mesh, e.scene);
    commitSimulators(e);
    paths.bakeMilliseconds = std::chrono::duration<float, std::milli>(std::chrono::steady_clock::now() - start).count();
}

IPLSimulationInputs sourceInputs(const Source& s) {
    IPLSimulationInputs in{};
    in.source.right = {1, 0, 0};
    in.source.up = {0, 1, 0};
    in.source.ahead = {0, 0, -1};
    in.source.origin = s.position;
    in.distanceAttenuationModel.type = IPL_DISTANCEATTENUATIONTYPE_INVERSEDISTANCE;
    in.distanceAttenuationModel.minDistance = s.minDistance;
    in.airAbsorptionModel.type = IPL_AIRABSORPTIONTYPE_DEFAULT;
    return in;
}

void prepareReverb(Engine& e) {
    Reverb& r = e.reverb;
    const ReverbQuality& quality = kReverbQuality[r.quality];
    IPLSimulationInputs in{};
    in.flags = IPL_SIMULATIONFLAGS_REFLECTIONS;
    in.source = e.listener;
    in.distanceAttenuationModel.type = IPL_DISTANCEATTENUATIONTYPE_DEFAULT;
    in.airAbsorptionModel.type = IPL_AIRABSORPTIONTYPE_DEFAULT;
    for (float& scale : in.reverbScale) scale = 1.0f;
    iplSourceSetInputs(r.source, IPL_SIMULATIONFLAGS_REFLECTIONS, &in);

    IPLSimulationSharedInputs shared{};
    shared.listener = e.listener;
    shared.numRays = quality.rays;
    shared.numBounces = quality.bounces;
    shared.duration = quality.seconds;
    shared.order = kReverbOrder;
    shared.irradianceMinDistance = 1.0f;
    iplSimulatorSetSharedInputs(r.simulator, IPL_SIMULATIONFLAGS_REFLECTIONS, &shared);
}

bool nearProbe(const Paths& paths, IPLVector3 at) {
    for (size_t i = 0; i < paths.positions.size(); ++i) {
        const IPLVector3 p = paths.positions[i];
        const float x = at.x - p.x, y = at.y - p.y, z = at.z - p.z;
        if (x * x + y * y + z * z < paths.radii[i] * paths.radii[i]) return true;
    }
    return false;
}

// Gives the simulated sources to the nearest sounds, those that play first. Sounds without probes around are left out:
// for them the simulator returns the way of another sound.
void preparePaths(Engine& e) {
    Paths& paths = e.paths;
    struct Candidate {
        Source* source;
        float order;
    };
    std::vector<Candidate> candidates;
    const bool inside = nearProbe(paths, e.listener.origin);
    for (Slot& slot : e.slots) {
        if (!inside) break;
        Source* s = slot.source.get();
        if (!s || s->destroying || !s->occlusion || s->pathVolume <= 0.0f) continue;
        const bool playing = s->params.playing && s->finishedSerial.load(std::memory_order_acquire) != s->params.serial;
        const float x = s->position.x - e.listener.origin.x, y = s->position.y - e.listener.origin.y,
                    z = s->position.z - e.listener.origin.z;
        const float distance = std::sqrt(x * x + y * y + z * z);
        if (distance < kPathRange && nearProbe(paths, s->position)) candidates.push_back({s, distance + (playing ? 0.0f : 1e6f)});
    }
    std::sort(candidates.begin(), candidates.end(), [](const Candidate& a, const Candidate& b) { return a.order < b.order; });

    static IPLDeviationModel deviation{IPL_DEVIATIONTYPE_DEFAULT};
    for (int i = 0; i < kMaxPathSources; ++i) {
        IPLSimulationInputs in{};
        paths.assigned[i] = 0;
        if (i < (int)candidates.size()) {
            in = sourceInputs(*candidates[i].source);
            in.flags = IPL_SIMULATIONFLAGS_PATHING;
            in.pathingProbes = paths.probes;
            in.bakedDataIdentifier = pathData();
            in.visRadius = 0.0f;
            in.visThreshold = 0.1f;
            in.visRange = kPathVisRange;
            in.pathingOrder = kPathOrder;
            in.enableValidation = IPL_TRUE;
            in.findAlternatePaths = IPL_TRUE;
            in.deviationModel = &deviation;
            paths.assigned[i] = candidates[i].source->id;
        }
        iplSourceSetInputs(paths.sources[i], IPL_SIMULATIONFLAGS_PATHING, &in);
    }

    IPLSimulationSharedInputs shared{};
    shared.listener = e.listener;
    shared.order = kPathOrder;
    iplSimulatorSetSharedInputs(paths.simulator, IPL_SIMULATIONFLAGS_PATHING, &shared);
}

// Hands the finished paths to their sounds. The worker must be idle.
void collectPaths(Engine& e) {
    Paths& paths = e.paths;
    if (!paths.resultsReady) return;
    paths.resultsReady = false;
    for (Slot& slot : e.slots) {
        if (!slot.source) continue;
        PathParams& path = slot.source->params.path;
        path = {};
        for (int i = 0; i < kMaxPathSources; ++i)
            if (paths.assigned[i] == slot.source->id) path = paths.results[i];
    }
}

void startSlow(Engine& e) {
    Worker& w = e.worker;
    if (e.deviceReady) {
        const auto now = std::chrono::steady_clock::now();
        if (now - w.lastRun < std::chrono::duration<float>(kSimulationInterval)) return;
        w.lastRun = now;
    } else {
        if (w.lastRunFrame >= 0 && e.renderedFrames - w.lastRunFrame < (int64_t)(kSimulationInterval * e.sampleRate)) return;
        w.lastRunFrame = e.renderedFrames;
    }
    w.reverb = e.reverb.enabled;
    w.paths = e.paths.enabled && e.paths.probes;
    if (!w.reverb && !w.paths) return;
    if (w.reverb) prepareReverb(e);
    if (w.paths) preparePaths(e);
    e.paths.resultsReady = w.paths;

    if (!e.deviceReady) {  // tests: the same result on every run
        simulateSlow(e);
        return;
    }
    if (!w.thread.joinable()) w.thread = std::thread(workerMain, std::ref(e));
    w.busy.store(true, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(w.mutex);
        w.requested = true;
    }
    w.wake.notify_one();
}

int initDevice(Engine& e) {
    ma_device_config config = ma_device_config_init(ma_device_type_playback);
    config.playback.format = ma_format_f32;
    config.playback.channels = 2;
    config.sampleRate = e.sampleRate;
    config.periodSizeInFrames = e.frameSize;
    config.dataCallback = deviceCallback;
    config.pUserData = &e;
    ma_result result = ma_device_init(nullptr, &config, &e.device);
    if (result != MA_SUCCESS) return fail(std::string("cannot open audio device: ") + ma_result_description(result));
    e.deviceReady = true;
    result = ma_device_start(&e.device);
    if (result != MA_SUCCESS) return fail(std::string("cannot start audio device: ") + ma_result_description(result));
    return 0;
}

ma_decoder_config clipConfig(int spatial) {
    return ma_decoder_config_init(ma_format_f32, spatial ? 1 : 2, g->sampleRate);
}

// Decodes everything into memory and closes the decoder.
int addClip(ma_decoder& decoder, ma_result result) {
    if (result != MA_SUCCESS) return fail(std::string("cannot open clip: ") + ma_result_description(result));
    auto clip = std::make_unique<Clip>();
    clip->channels = (int)decoder.outputChannels;
    constexpr int kChunk = 16384;
    for (;;) {
        clip->samples.resize((clip->frames + kChunk) * clip->channels);
        ma_uint64 got = 0;
        result = ma_decoder_read_pcm_frames(&decoder, clip->samples.data() + clip->frames * clip->channels, kChunk, &got);
        clip->frames += (int64_t)got;
        if (result != MA_SUCCESS || got == 0) break;
    }
    ma_decoder_uninit(&decoder);
    if (result != MA_SUCCESS && result != MA_AT_END) return fail(std::string("cannot decode clip: ") + ma_result_description(result));
    if (clip->frames == 0) return fail("clip is empty");
    clip->samples.resize(clip->frames * clip->channels);
    clip->samples.shrink_to_fit();
    g->clips.push_back(std::move(clip));
    return (int)g->clips.size() - 1;
}

}  // namespace

int ra_init(int sampleRate, int frameSize, int useDevice) {
    if (g) return fail("already initialised");
    if (sampleRate < 8000 || frameSize < 64) return fail("bad sample rate or frame size");
    g = std::make_unique<Engine>();
    Engine& e = *g;
    e.sampleRate = sampleRate;
    e.frameSize = e.blockPos = frameSize;
    e.monoData.resize(frameSize);
    e.wetData.resize(frameSize);
    e.leftData.resize(frameSize);
    e.rightData.resize(frameSize);
    e.block.resize(frameSize * 2);
    e.listener.right = {1, 0, 0};
    e.listener.up = {0, 1, 0};
    e.listener.ahead = {0, 0, -1};

    if (initSteamAudio(e) != 0 || initReverb(e) != 0 || initPaths(e) != 0 || (useDevice && initDevice(e) != 0)) {
        ra_shutdown();
        return -1;
    }
    return 0;
}

void ra_shutdown() {
    if (!g) return;
    Engine& e = *g;
    if (e.deviceReady) ma_device_uninit(&e.device);  // waits for the audio thread
    stopWorker(e.worker);
    releaseReverb(e.reverb);
    releasePaths(e.paths);
    for (Slot& slot : e.slots)
        if (slot.source) releaseSource(e, *slot.source);
    for (MeshSlot& slot : e.meshes)
        if (slot.mesh) iplStaticMeshRelease(&slot.mesh);
    if (e.simulator) iplSimulatorRelease(&e.simulator);
    if (e.scene) iplSceneRelease(&e.scene);
    if (e.hrtf) iplHRTFRelease(&e.hrtf);
    if (e.context) iplContextRelease(&e.context);
    g.reset();
}

const char* ra_last_error() { return g_error.c_str(); }

void ra_update() {
    if (!g) return;
    Engine& e = *g;

    for (Slot& slot : e.slots) {
        if (slot.state.load(std::memory_order_acquire) != kReleased) continue;
        releaseSource(e, *slot.source);
        slot.source.reset();
        slot.state.store(kFree, std::memory_order_release);
    }
    const bool idle = !e.worker.busy.load(std::memory_order_acquire);
    if (idle) {
        collectPaths(e);
        if (e.sceneDirty) commitScene(e);
        if (e.paths.dirty) bakePaths(e);
    }
    if (e.simulatorDirty) iplSimulatorCommit(e.simulator);
    e.simulatorDirty = false;

    IPLSimulationSharedInputs shared{};
    shared.listener = e.listener;
    iplSimulatorSetSharedInputs(e.simulator, IPL_SIMULATIONFLAGS_DIRECT, &shared);

    for (Slot& slot : e.slots) {
        if (!slot.source || slot.source->destroying) continue;
        Source& s = *slot.source;
        IPLSimulationInputs in = sourceInputs(s);
        in.flags = IPL_SIMULATIONFLAGS_DIRECT;
        in.directFlags = (IPLDirectSimulationFlags)(IPL_DIRECTSIMULATIONFLAGS_DISTANCEATTENUATION |
                                                    IPL_DIRECTSIMULATIONFLAGS_AIRABSORPTION);
        if (s.occlusion)
            in.directFlags = (IPLDirectSimulationFlags)(in.directFlags | IPL_DIRECTSIMULATIONFLAGS_OCCLUSION |
                                                        IPL_DIRECTSIMULATIONFLAGS_TRANSMISSION);
        in.occlusionType = IPL_OCCLUSIONTYPE_VOLUMETRIC;
        in.occlusionRadius = s.occlusionRadius;
        in.numOcclusionSamples = 32;
        in.numTransmissionRays = 4;
        iplSourceSetInputs(s.sim, IPL_SIMULATIONFLAGS_DIRECT, &in);
    }

    iplSimulatorRunDirect(e.simulator);

    for (Slot& slot : e.slots) {
        if (!slot.source || slot.source->destroying) continue;
        Source& s = *slot.source;
        IPLSimulationOutputs out{};
        iplSourceGetOutputs(s.sim, IPL_SIMULATIONFLAGS_DIRECT, &out);
        s.params.direct = out.direct;
        // Steam Audio only limits 1/distance at minDistance; it has to be 1 there.
        float& attenuation = s.params.direct.distanceAttenuation;
        attenuation = std::min(attenuation * s.minDistance, 1.0f);
        // The physical loss makes a concrete house silent; a power keeps the order of the materials.
        for (float& band : s.params.direct.transmission) band = std::pow(band, e.wallMuffling);
        s.params.direct.transmissionType = IPL_TRANSMISSIONTYPE_FREQDEPENDENT;
        int flags = IPL_DIRECTEFFECTFLAGS_APPLYDISTANCEATTENUATION | IPL_DIRECTEFFECTFLAGS_APPLYAIRABSORPTION;
        if (s.occlusion) flags |= IPL_DIRECTEFFECTFLAGS_APPLYOCCLUSION | IPL_DIRECTEFFECTFLAGS_APPLYTRANSMISSION;
        s.params.direct.flags = (IPLDirectEffectFlags)flags;
        s.params.direction = iplCalculateRelativeDirection(e.context, s.position, e.listener.origin,
                                                           e.listener.ahead, e.listener.up);
        SourceParams params = s.params;
        // The path fades in as the straight way closes, so that a sound is never heard twice.
        const bool path = e.paths.enabled && e.paths.probes && s.occlusion;
        params.path.gain *= path ? e.paths.volume * s.pathVolume * (1.0f - s.params.direct.occlusion) : 0.0f;
        const float loudness = params.path.sh[0] * 3.5449077f;
        if (loudness > 0.0f) params.path.gain *= std::min(s.minDistance, 1.0f / loudness);
        s.pathLoudness = params.path.gain * loudness;
        s.shared.publish(params);
    }
    e.paths.listener.publish(e.listener);
    e.reverb.output.publish({e.listener, e.reverb.enabled ? e.reverb.volume : 0.0f});
    if (idle) startSlow(e);
}

void ra_render(float* out, int frames) {
    if (!g || g->deviceReady) return;
    render(*g, out, frames);
    g->renderedFrames += frames;
}

void ra_set_master_volume(float volume) {
    if (g) g->masterVolume.store(std::max(volume, 0.0f), std::memory_order_relaxed);
}

void ra_set_wall_muffling(float amount) {
    if (g) g->wallMuffling = std::clamp(amount, 0.0f, 1.0f);
}

void ra_set_reverb(int enabled, float volume, int quality) {
    if (!g) return;
    g->reverb.enabled = enabled != 0;
    g->reverb.volume = std::max(volume, 0.0f);
    g->reverb.quality = std::clamp(quality, 0, 2);
}

float ra_reverb_milliseconds() { return g ? g->reverb.lastMilliseconds.load() : 0.0f; }

int ra_paths_add_volume(const float center[3], const float x[3], const float y[3], const float z[3], float spacing, float height) {
    if (!g) return fail("not initialised");
    if (spacing < 0.1f) return fail("probe spacing is too small");
    PathVolume volume;
    // The unit cube of Steam Audio has its height along Y and, unlike its documentation says, its middle at 0.
    const IPLVector3 c = toIpl(center), right = toIpl(x), up = toIpl(z), forward = toIpl(y);
    const float columns[3][3] = {{right.x, right.y, right.z}, {up.x, up.y, up.z}, {-forward.x, -forward.y, -forward.z}};
    const float middle[3] = {c.x, c.y, c.z};
    for (int row = 0; row < 3; ++row) {
        for (int column = 0; column < 3; ++column) volume.box.elements[row][column] = columns[column][row];
        volume.box.elements[row][3] = middle[row];
    }
    volume.box.elements[3][3] = 1.0f;
    volume.spacing = spacing;
    volume.height = height;
    volume.used = true;
    g->paths.dirty = true;
    for (size_t i = 0; i < g->paths.volumes.size(); ++i) {
        if (g->paths.volumes[i].used) continue;
        g->paths.volumes[i] = volume;
        return (int)i;
    }
    g->paths.volumes.push_back(volume);
    return (int)g->paths.volumes.size() - 1;
}

void ra_paths_remove_volume(int volume) {
    if (!g || volume < 0 || volume >= (int)g->paths.volumes.size()) return;
    g->paths.volumes[volume].used = false;
    g->paths.dirty = true;
}

void ra_set_paths(int enabled, float volume) {
    if (!g) return;
    g->paths.enabled = enabled != 0;
    g->paths.volume = std::max(volume, 0.0f);
}

int ra_paths_probe_count() { return g ? (int)g->paths.positions.size() : 0; }

void ra_paths_probe(int index, float pos[3]) {
    if (!g || index < 0 || index >= (int)g->paths.positions.size()) return;
    const IPLVector3 p = g->paths.positions[index];
    pos[0] = p.x;
    pos[1] = -p.z;
    pos[2] = p.y;
}

float ra_paths_bake_milliseconds() { return g ? g->paths.bakeMilliseconds : 0.0f; }

float ra_paths_milliseconds() { return g ? g->paths.lastMilliseconds.load() : 0.0f; }

int ra_clip_load(const wchar_t* path, int spatial) {
    if (!g) return fail("not initialised");
    const ma_decoder_config config = clipConfig(spatial);
    ma_decoder decoder;
    return addClip(decoder, ma_decoder_init_file_w(path, &config, &decoder));
}

int ra_clip_load_memory(const void* data, int size, int spatial) {
    if (!g) return fail("not initialised");
    if (!data || size <= 0) return fail("clip is empty");
    const ma_decoder_config config = clipConfig(spatial);
    ma_decoder decoder;
    return addClip(decoder, ma_decoder_init_memory(data, (size_t)size, &config, &decoder));
}

float ra_clip_length(int clip) {
    if (!g || clip < 0 || clip >= (int)g->clips.size()) return 0.0f;
    return (float)g->clips[clip]->frames / g->sampleRate;
}

void ra_listener_set(const float pos[3], const float forward[3], const float up[3]) {
    if (!g) return;
    IPLCoordinateSpace3& l = g->listener;
    l.origin = toIpl(pos);
    l.ahead = normalized(toIpl(forward), {0, 0, -1});
    l.right = normalized(cross(l.ahead, toIpl(up)), {1, 0, 0});
    l.up = cross(l.right, l.ahead);
}

int ra_source_create() {
    if (!g) return fail("not initialised");
    Engine& e = *g;
    for (int i = 0; i < kMaxSources; ++i) {
        if (e.slots[i].state.load(std::memory_order_acquire) != kFree) continue;
        auto s = std::make_unique<Source>();
        IPLAudioSettings audio{e.sampleRate, e.frameSize};
        IPLBinauralEffectSettings binaural{e.hrtf};
        IPLDirectEffectSettings direct{1};
        IPLPathEffectSettings path{};
        path.maxOrder = kPathOrder;
        path.spatialize = IPL_FALSE;
        IPLSourceSettings sim{IPL_SIMULATIONFLAGS_DIRECT};
        s->id = ++e.lastSourceId;
        if (iplBinauralEffectCreate(e.context, &audio, &binaural, &s->binaural) != IPL_STATUS_SUCCESS ||
            iplDirectEffectCreate(e.context, &audio, &direct, &s->directEffect) != IPL_STATUS_SUCCESS ||
            iplPathEffectCreate(e.context, &audio, &path, &s->pathEffect) != IPL_STATUS_SUCCESS ||
            iplSourceCreate(e.simulator, &sim, &s->sim) != IPL_STATUS_SUCCESS) {
            releaseSource(e, *s);
            return fail("cannot create source");
        }
        iplSourceAdd(s->sim, e.simulator);
        e.simulatorDirty = true;
        e.slots[i].source = std::move(s);
        e.slots[i].state.store(kLive, std::memory_order_release);
        return i;
    }
    return fail("too many sources");
}

void ra_source_destroy(int source) {
    if (Source* s = find(source)) {
        s->destroying = true;
        g->slots[source].state.store(kRemoving, std::memory_order_release);
    }
}

void ra_source_play(int source, int clip, int loop) {
    Source* s = find(source);
    if (!s || clip < 0 || clip >= (int)g->clips.size()) return;
    s->params.clip = g->clips[clip].get();
    s->params.loop = loop != 0;
    s->params.playing = true;
    ++s->params.serial;
}

void ra_source_stop(int source) {
    if (Source* s = find(source)) s->params.playing = false;
}

int ra_source_is_playing(int source) {
    Source* s = find(source);
    return s && s->params.playing && s->finishedSerial.load(std::memory_order_acquire) != s->params.serial;
}

void ra_source_set_position(int source, const float pos[3]) {
    if (Source* s = find(source)) s->position = toIpl(pos);
}

void ra_source_set_volume(int source, float volume) {
    if (Source* s = find(source)) s->params.volume = std::max(volume, 0.0f);
}

void ra_source_set_reverb(int source, float amount) {
    if (Source* s = find(source)) s->params.reverb = std::max(amount, 0.0f);
}

void ra_source_set_paths(int source, float amount) {
    if (Source* s = find(source)) s->pathVolume = std::max(amount, 0.0f);
}

float ra_source_get_path_loudness(int source) {
    Source* s = find(source);
    return s ? s->pathLoudness : 0.0f;
}

void ra_source_set_min_distance(int source, float metres) {
    if (Source* s = find(source)) s->minDistance = std::max(metres, 0.01f);
}

void ra_source_set_occlusion(int source, int enabled, float radius) {
    if (Source* s = find(source)) {
        s->occlusion = enabled != 0;
        s->occlusionRadius = std::max(radius, 0.01f);
    }
}

float ra_source_get_visibility(int source) {
    Source* s = find(source);
    return s && s->occlusion ? s->params.direct.occlusion : 1.0f;
}

int ra_mesh_add(const float* vertices, int vertexCount, const int* indices, int triangleCount, int mat, int movable) {
    if (!g) return fail("not initialised");
    if (!vertices || !indices || vertexCount < 3 || triangleCount < 1) return fail("empty mesh");
    for (int i = 0; i < triangleCount * 3; ++i)
        if (indices[i] < 0 || indices[i] >= vertexCount) return fail("mesh index out of range");

    std::vector<IPLVector3> points(vertexCount);
    for (int i = 0; i < vertexCount; ++i) points[i] = toIpl(vertices + i * 3);
    std::vector<IPLTriangle> triangles(triangleCount);
    for (int i = 0; i < triangleCount; ++i) triangles[i] = {{indices[i * 3], indices[i * 3 + 1], indices[i * 3 + 2]}};
    std::vector<IPLint32> materialIndices(triangleCount, 0);
    IPLMaterial materials[] = {material(mat)};

    IPLStaticMeshSettings settings{vertexCount, triangleCount, 1, points.data(), triangles.data(), materialIndices.data(), materials};
    IPLStaticMesh mesh = nullptr;
    if (iplStaticMeshCreate(g->scene, &settings, &mesh) != IPL_STATUS_SUCCESS) return fail("iplStaticMeshCreate failed");
    g->sceneDirty = true;
    for (size_t i = 0; i < g->meshes.size(); ++i) {
        if (g->meshes[i].state != kMeshFree) continue;
        g->meshes[i] = {mesh, kMeshAdding, movable != 0};
        return (int)i;
    }
    g->meshes.push_back({mesh, kMeshAdding, movable != 0});
    return (int)g->meshes.size() - 1;
}

void ra_mesh_remove(int mesh) {
    if (!g || mesh < 0 || mesh >= (int)g->meshes.size()) return;
    MeshSlot& slot = g->meshes[mesh];
    if (slot.state == kMeshAdding) {
        iplStaticMeshRelease(&slot.mesh);
        slot.state = kMeshFree;
    } else if (slot.state == kMeshInScene) {
        slot.state = kMeshRemoving;
        g->sceneDirty = true;
    }
}
