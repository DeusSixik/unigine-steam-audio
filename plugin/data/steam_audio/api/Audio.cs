using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RakeAudio;

public enum AudioMaterial { Generic, Wood, Metal, Concrete, Rock, Ground, Glass }

public enum ReverbQuality { Low, Medium, High }

/// <summary>
/// The sound engine. Coordinates are Unigine's: metres, X right, Y forward, Z up.
/// Call everything from the game thread, and <see cref="Update"/> once per frame.
/// </summary>
public static class Audio
{
    /// <param name="useDevice">false opens no audio output; read the sound with <see cref="Render"/> instead.</param>
    public static void Init(int sampleRate = 48000, int frameSize = 512, bool useDevice = true) =>
        Native.Check(Native.ra_init(sampleRate, frameSize, useDevice ? 1 : 0));

    public static void Shutdown() => Native.ra_shutdown();

    /// <summary>Applies all changes made since the last call and recomputes occlusion.</summary>
    public static void Update() => Native.ra_update();

    public static void SetListener(Vector3 position, Vector3 forward, Vector3 up) =>
        Native.ra_listener_set(position, forward, up);

    public static float MasterVolume { set => Native.ra_set_master_volume(value); }

    /// <summary>How much walls take away: 1 = physically correct (a concrete house is silent), 0 = nothing. Default 0.4.</summary>
    public static float WallMuffling { set => Native.ra_set_wall_muffling(value); }

    /// <summary>
    /// Echo of the place where the listener stands, computed from the <see cref="AudioMesh"/> geometry. Off by default.
    /// Rooms need a floor, walls and a ceiling.
    /// </summary>
    public static void SetReverb(bool enabled, float volume = 1, ReverbQuality quality = ReverbQuality.Medium) =>
        Native.ra_set_reverb(enabled ? 1 : 0, volume, (int)quality);

    /// <summary>How long the last echo simulation took, in ms. It runs on its own thread.</summary>
    public static float ReverbMilliseconds => Native.ra_reverb_milliseconds();

    /// <summary>
    /// Sound going around obstacles through doors and openings. Off by default. Works inside <see cref="AudioPathVolume"/>s
    /// for the 16 nearest sounds with occlusion.
    /// </summary>
    public static void SetPaths(bool enabled, float volume = 1) => Native.ra_set_paths(enabled ? 1 : 0, volume);

    /// <summary>How long the last search for paths took, in ms. It runs on the same thread as the echo.</summary>
    public static float PathMilliseconds => Native.ra_paths_milliseconds();

    /// <summary>Writes interleaved stereo. Only works after Init with useDevice: false.</summary>
    public static void Render(Span<float> stereo) =>
        Native.ra_render(ref MemoryMarshal.GetReference(stereo), stereo.Length / 2);
}

/// <summary>A sound file decoded into memory (OGG, WAV, MP3, FLAC). Stays loaded until <see cref="Audio.Shutdown"/>.</summary>
public sealed class AudioClip
{
    internal int Id { get; }
    public float Length => Native.ra_clip_length(Id);

    /// <param name="spatial">true: mixed to mono and placed in 3D. false: plain stereo, for wind, rain and music.</param>
    public AudioClip(string path, bool spatial = true) => Id = Native.Check(Native.ra_clip_load(path, spatial ? 1 : 0));

    /// <summary>Loads from the contents of a sound file, for engines that keep assets in packages.</summary>
    public AudioClip(ReadOnlySpan<byte> file, bool spatial = true) =>
        Id = Native.Check(Native.ra_clip_load_memory(in MemoryMarshal.GetReference(file), file.Length, spatial ? 1 : 0));
}

public sealed class AudioSource : IDisposable
{
    private int id = Native.Check(Native.ra_source_create());

    public Vector3 Position { set => Native.ra_source_set_position(id, value); }
    public float Volume { set => Native.ra_source_set_volume(id, value); }

    /// <summary>How much of the sound goes into the echo, 1 = normal. 3D sounds only.</summary>
    public float Reverb { set => Native.ra_source_set_reverb(id, value); }

    /// <summary>How much of the sound goes around obstacles, 1 = normal.</summary>
    public float Paths { set => Native.ra_source_set_paths(id, value); }

    /// <summary>Volume of the way around obstacles: 1 = as loud as the sound itself, 0 = there is no way.</summary>
    public float PathLoudness => Native.ra_source_get_path_loudness(id);

    /// <summary>Within this distance the sound keeps full volume; beyond it, volume falls as 1/distance.</summary>
    public float MinDistance { set => Native.ra_source_set_min_distance(id, value); }

    public bool IsPlaying => Native.ra_source_is_playing(id) != 0;

    /// <summary>1 = heard directly, 0 = completely behind geometry.</summary>
    public float Visibility => Native.ra_source_get_visibility(id);

    /// <param name="radius">Approximate size of the sound's source; larger gives a softer transition at corners.</param>
    public void SetOcclusion(bool enabled, float radius = 0.5f) => Native.ra_source_set_occlusion(id, enabled ? 1 : 0, radius);

    public void Play(AudioClip clip, bool loop = false) => Native.ra_source_play(id, clip.Id, loop ? 1 : 0);
    public void Stop() => Native.ra_source_stop(id);

    public void Dispose()
    {
        if (id < 0) return;
        Native.ra_source_destroy(id);
        id = -1;
    }
}

/// <summary>Static geometry that blocks sound. Use simplified meshes: walls, terrain, large rocks.</summary>
public sealed class AudioMesh : IDisposable
{
    private int id;

    /// <param name="movable">
    /// true for doors: paths are looked for as if the mesh was not there, and dropped while it blocks them.
    /// </param>
    public AudioMesh(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices,
        AudioMaterial material = AudioMaterial.Generic, bool movable = false)
    {
        id = Native.Check(Native.ra_mesh_add(in MemoryMarshal.GetReference(vertices), vertices.Length,
            in MemoryMarshal.GetReference(indices), indices.Length / 3, (int)material, movable ? 1 : 0));
    }

    public static AudioMesh Box(Vector3 min, Vector3 max, AudioMaterial material = AudioMaterial.Generic, bool movable = false)
    {
        Span<Vector3> v = stackalloc Vector3[8];
        for (int i = 0; i < 8; i++)
            v[i] = new((i & 1) != 0 ? max.X : min.X, (i & 2) != 0 ? max.Y : min.Y, (i & 4) != 0 ? max.Z : min.Z);
        return new AudioMesh(v,
        [
            0, 2, 1, 1, 2, 3,  4, 5, 6, 5, 7, 6,
            0, 1, 4, 1, 5, 4,  2, 6, 3, 3, 6, 7,
            0, 4, 2, 2, 4, 6,  1, 3, 5, 3, 7, 5,
        ], material, movable);
    }

    public void Dispose()
    {
        if (id < 0) return;
        Native.ra_mesh_remove(id);
        id = -1;
    }
}

/// <summary>
/// A box in which sound finds its way around obstacles. It is filled with probes above every floor; the paths between
/// all of them are found in the next <see cref="Audio.Update"/>, so add volumes and geometry while loading.
/// </summary>
public sealed class AudioPathVolume : IDisposable
{
    private int id;

    /// <param name="x">Full edge of the box, like <paramref name="y"/> and <paramref name="z"/>; z points up.</param>
    /// <param name="spacing">Metres between probes. Must leave a probe or two in every room and at every door.</param>
    /// <param name="height">Metres above the floor.</param>
    public AudioPathVolume(Vector3 center, Vector3 x, Vector3 y, Vector3 z, float spacing = 1.5f, float height = 1.5f) =>
        id = Native.Check(Native.ra_paths_add_volume(center, x, y, z, spacing, height));

    /// <summary>All probes of all volumes, as of the last <see cref="Audio.Update"/>.</summary>
    public static Vector3[] Probes
    {
        get
        {
            var probes = new Vector3[Native.ra_paths_probe_count()];
            for (int i = 0; i < probes.Length; i++) Native.ra_paths_probe(i, out probes[i]);
            return probes;
        }
    }

    /// <summary>How long it took to find the paths between all probes, in ms.</summary>
    public static float BakeMilliseconds => Native.ra_paths_bake_milliseconds();

    public void Dispose()
    {
        if (id < 0) return;
        Native.ra_paths_remove_volume(id);
        id = -1;
    }
}
