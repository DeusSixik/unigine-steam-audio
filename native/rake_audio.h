// C API of rake_audio.dll. Positions are in Unigine world space: metres, X right, Y forward, Z up.
// All functions except ra_render must be called from one thread (the game thread).
// Changes to sources and the listener take effect on the next ra_update().
#pragma once
#include <stdint.h>
#include <wchar.h>

#ifdef RAKE_AUDIO_EXPORTS
#define RA_API extern "C" __declspec(dllexport)
#else
#define RA_API extern "C" __declspec(dllimport)
#endif

enum RaMaterial { RA_GENERIC, RA_WOOD, RA_METAL, RA_CONCRETE, RA_ROCK, RA_GROUND, RA_GLASS, RA_MATERIAL_COUNT };

// Returns 0 on success; see ra_last_error() otherwise.
// useDevice = 0 opens no audio output: the caller pulls audio with ra_render (tests, recording).
RA_API int  ra_init(int sampleRate, int frameSize, int useDevice);
RA_API void ra_shutdown();
RA_API const char* ra_last_error();
RA_API void ra_update();
RA_API void ra_render(float* stereoInterleaved, int frames);
RA_API void ra_set_master_volume(float volume);

// How much walls take away: 1 = physically correct (a concrete house is silent), 0 = nothing. Default 0.4.
RA_API void ra_set_wall_muffling(float amount);
// Echo of the place where the listener stands, off by default. quality: 0 low, 1 medium, 2 high.
RA_API void ra_set_reverb(int enabled, float volume, int quality);
// Duration of the last echo simulation. It runs on its own thread.
RA_API float ra_reverb_milliseconds();

// Sound going around obstacles through doors and openings, off by default. Works inside the volumes below, for the
// nearest sounds that have occlusion on.
RA_API void ra_set_paths(int enabled, float volume);
// Fills a box with probes `height` metres above every floor and `spacing` apart. x, y, z: full edges of the box, z up.
// The paths between all probes are found in the next ra_update(), which can take long. Returns -1 on error.
RA_API int  ra_paths_add_volume(const float center[3], const float x[3], const float y[3], const float z[3], float spacing, float height);
RA_API void ra_paths_remove_volume(int volume);
RA_API int  ra_paths_probe_count();
RA_API void ra_paths_probe(int index, float pos[3]);
RA_API float ra_paths_bake_milliseconds();
// Duration of the last search for paths. It runs on the same thread as the echo.
RA_API float ra_paths_milliseconds();

// spatial = 1: mixed down to mono for 3D. spatial = 0: stereo, played without HRTF. Returns -1 on error.
RA_API int  ra_clip_load(const wchar_t* path, int spatial);
// The same from a whole file already in memory; the data can be freed afterwards.
RA_API int  ra_clip_load_memory(const void* data, int size, int spatial);
RA_API float ra_clip_length(int clip);

RA_API void ra_listener_set(const float pos[3], const float forward[3], const float up[3]);

RA_API int  ra_source_create();
RA_API void ra_source_destroy(int source);
RA_API void ra_source_play(int source, int clip, int loop);
RA_API void ra_source_stop(int source);
RA_API int  ra_source_is_playing(int source);
RA_API void ra_source_set_position(int source, const float pos[3]);
RA_API void ra_source_set_volume(int source, float volume);
// How much of the sound goes into the echo, 1 = normal. 3D sounds only.
RA_API void ra_source_set_reverb(int source, float amount);
// How much of the sound goes around obstacles, 1 = normal.
RA_API void ra_source_set_paths(int source, float amount);
// Volume of the way around obstacles as of the last ra_update(), 1 = as loud as the sound itself, 0 = no way.
RA_API float ra_source_get_path_loudness(int source);
RA_API void ra_source_set_min_distance(int source, float metres);
RA_API void ra_source_set_occlusion(int source, int enabled, float radius);
// 1 = fully audible, 0 = fully blocked, as of the last ra_update().
RA_API float ra_source_get_visibility(int source);

// vertices: xyz triples; indices: counter-clockwise triangles. Returns -1 on error.
// Meshes are added and removed between two echo simulations, so it may take a few updates.
// movable = 1 for doors: paths are looked for as if the mesh was not there, and dropped while it blocks them.
RA_API int  ra_mesh_add(const float* vertices, int vertexCount, const int* indices, int triangleCount, int material, int movable);
RA_API void ra_mesh_remove(int mesh);
