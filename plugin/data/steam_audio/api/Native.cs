using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RakeAudio;

/// <summary>
/// Raw functions of rake_audio.dll, see native/rake_audio.h. No unsafe code: UNIGINE projects do not allow it by default.
/// </summary>
internal static class Native
{
    private const string Dll = "rake_audio";

    [DllImport(Dll)] public static extern int ra_init(int sampleRate, int frameSize, int useDevice);
    [DllImport(Dll)] public static extern void ra_shutdown();
    [DllImport(Dll)] public static extern nint ra_last_error();
    [DllImport(Dll)] public static extern void ra_update();
    [DllImport(Dll)] public static extern void ra_render(ref float output, int frames);
    [DllImport(Dll)] public static extern void ra_set_master_volume(float volume);
    [DllImport(Dll)] public static extern void ra_set_wall_muffling(float amount);
    [DllImport(Dll)] public static extern void ra_set_reverb(int enabled, float volume, int quality);
    [DllImport(Dll)] public static extern float ra_reverb_milliseconds();

    [DllImport(Dll)] public static extern void ra_set_paths(int enabled, float volume);
    [DllImport(Dll)]
    public static extern int ra_paths_add_volume(in Vector3 center, in Vector3 x, in Vector3 y, in Vector3 z, float spacing, float height);
    [DllImport(Dll)] public static extern void ra_paths_remove_volume(int volume);
    [DllImport(Dll)] public static extern int ra_paths_probe_count();
    [DllImport(Dll)] public static extern void ra_paths_probe(int index, out Vector3 position);
    [DllImport(Dll)] public static extern float ra_paths_bake_milliseconds();
    [DllImport(Dll)] public static extern float ra_paths_milliseconds();

    [DllImport(Dll, CharSet = CharSet.Unicode)]
    public static extern int ra_clip_load(string path, int spatial);
    [DllImport(Dll)] public static extern int ra_clip_load_memory(in byte data, int size, int spatial);
    [DllImport(Dll)] public static extern float ra_clip_length(int clip);

    [DllImport(Dll)] public static extern void ra_listener_set(in Vector3 position, in Vector3 forward, in Vector3 up);

    [DllImport(Dll)] public static extern int ra_source_create();
    [DllImport(Dll)] public static extern void ra_source_destroy(int source);
    [DllImport(Dll)] public static extern void ra_source_play(int source, int clip, int loop);
    [DllImport(Dll)] public static extern void ra_source_stop(int source);
    [DllImport(Dll)] public static extern int ra_source_is_playing(int source);
    [DllImport(Dll)] public static extern void ra_source_set_position(int source, in Vector3 position);
    [DllImport(Dll)] public static extern void ra_source_set_volume(int source, float volume);
    [DllImport(Dll)] public static extern void ra_source_set_reverb(int source, float amount);
    [DllImport(Dll)] public static extern void ra_source_set_paths(int source, float amount);
    [DllImport(Dll)] public static extern float ra_source_get_path_loudness(int source);
    [DllImport(Dll)] public static extern void ra_source_set_min_distance(int source, float metres);
    [DllImport(Dll)] public static extern void ra_source_set_occlusion(int source, int enabled, float radius);
    [DllImport(Dll)] public static extern float ra_source_get_visibility(int source);

    [DllImport(Dll)]
    public static extern int ra_mesh_add(in Vector3 vertices, int vertexCount, in int indices, int triangleCount, int material, int movable);
    [DllImport(Dll)] public static extern void ra_mesh_remove(int mesh);

    public static int Check(int result) =>
        result >= 0 ? result : throw new AudioException(Marshal.PtrToStringUTF8(ra_last_error()) ?? "unknown audio error");
}

public sealed class AudioException(string message) : Exception(message);
