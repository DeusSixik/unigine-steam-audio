using System.Numerics;
using System.Runtime.InteropServices;

[assembly: System.Runtime.CompilerServices.DisableRuntimeMarshalling]

namespace RakeAudio;

/// <summary>Raw functions of rake_audio.dll, see native/rake_audio.h.</summary>
internal static unsafe partial class Native
{
    private const string Dll = "rake_audio";

    [LibraryImport(Dll)] public static partial int ra_init(int sampleRate, int frameSize, int useDevice);
    [LibraryImport(Dll)] public static partial void ra_shutdown();
    [LibraryImport(Dll)] public static partial nint ra_last_error();
    [LibraryImport(Dll)] public static partial void ra_update();
    [LibraryImport(Dll)] public static partial void ra_render(float* output, int frames);
    [LibraryImport(Dll)] public static partial void ra_set_master_volume(float volume);
    [LibraryImport(Dll)] public static partial void ra_set_wall_muffling(float amount);
    [LibraryImport(Dll)] public static partial void ra_set_reverb(int enabled, float volume, int quality);
    [LibraryImport(Dll)] public static partial float ra_reverb_milliseconds();

    [LibraryImport(Dll)] public static partial void ra_set_paths(int enabled, float volume);
    [LibraryImport(Dll)]
    public static partial int ra_paths_add_volume(in Vector3 center, in Vector3 x, in Vector3 y, in Vector3 z, float spacing, float height);
    [LibraryImport(Dll)] public static partial void ra_paths_remove_volume(int volume);
    [LibraryImport(Dll)] public static partial int ra_paths_probe_count();
    [LibraryImport(Dll)] public static partial void ra_paths_probe(int index, out Vector3 position);
    [LibraryImport(Dll)] public static partial float ra_paths_bake_milliseconds();
    [LibraryImport(Dll)] public static partial float ra_paths_milliseconds();

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int ra_clip_load(string path, int spatial);
    [LibraryImport(Dll)] public static partial int ra_clip_load_memory(byte* data, int size, int spatial);
    [LibraryImport(Dll)] public static partial float ra_clip_length(int clip);

    [LibraryImport(Dll)] public static partial void ra_listener_set(in Vector3 position, in Vector3 forward, in Vector3 up);

    [LibraryImport(Dll)] public static partial int ra_source_create();
    [LibraryImport(Dll)] public static partial void ra_source_destroy(int source);
    [LibraryImport(Dll)] public static partial void ra_source_play(int source, int clip, int loop);
    [LibraryImport(Dll)] public static partial void ra_source_stop(int source);
    [LibraryImport(Dll)] public static partial int ra_source_is_playing(int source);
    [LibraryImport(Dll)] public static partial void ra_source_set_position(int source, in Vector3 position);
    [LibraryImport(Dll)] public static partial void ra_source_set_volume(int source, float volume);
    [LibraryImport(Dll)] public static partial void ra_source_set_reverb(int source, float amount);
    [LibraryImport(Dll)] public static partial void ra_source_set_paths(int source, float amount);
    [LibraryImport(Dll)] public static partial float ra_source_get_path_loudness(int source);
    [LibraryImport(Dll)] public static partial void ra_source_set_min_distance(int source, float metres);
    [LibraryImport(Dll)] public static partial void ra_source_set_occlusion(int source, int enabled, float radius);
    [LibraryImport(Dll)] public static partial float ra_source_get_visibility(int source);

    [LibraryImport(Dll)]
    public static partial int ra_mesh_add(Vector3* vertices, int vertexCount, int* indices, int triangleCount, int material, int movable);
    [LibraryImport(Dll)] public static partial void ra_mesh_remove(int mesh);

    public static int Check(int result) =>
        result >= 0 ? result : throw new AudioException(Marshal.PtrToStringUTF8(ra_last_error()) ?? "unknown audio error");
}

public sealed class AudioException(string message) : Exception(message);
