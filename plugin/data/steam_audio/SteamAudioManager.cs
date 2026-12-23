using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using RakeAudio;
using Unigine;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// Runs Steam Audio for the current world. Put exactly one on any node.
/// Hears from Game.PlayerListener or, if it is not set, from the current camera.
/// </summary>
public partial class SteamAudioManager : Component
{
	[ParameterSlider(Min = 0.0f, Max = 1.0f, Tooltip = "Volume of all sounds")]
	public float masterVolume = 1.0f;

	[ParameterSlider(Min = 0.0f, Max = 1.0f, Tooltip = "How much walls muffle: 1 - physically correct, concrete is silent behind; 0 - not at all")]
	public float wallMuffling = 0.4f;

	[Parameter(Tooltip = "Echo of the place where the listener stands. Rooms need a floor, walls and a ceiling with SteamAudioGeometry")]
	public bool reverb = true;

	// Same order as RakeAudio.ReverbQuality.
	public enum REVERB_QUALITY { LOW, MEDIUM, HIGH }

	[ParameterCondition(nameof(reverb), 1)]
	[ParameterSlider(Min = 0.0f, Max = 2.0f, Tooltip = "Volume of the echo, 1 - physically correct")]
	public float reverbVolume = 1.0f;

	[ParameterCondition(nameof(reverb), 1)]
	[Parameter(Tooltip = "Higher: smoother and longer echo, more CPU load")]
	public REVERB_QUALITY reverbQuality = REVERB_QUALITY.MEDIUM;

	[Parameter(Tooltip = "Sound goes around obstacles through doors and openings. Works inside the boxes of SteamAudioProbes")]
	public bool paths = true;

	[ParameterCondition(nameof(paths), 1)]
	[ParameterSlider(Min = 0.0f, Max = 2.0f, Tooltip = "Volume of the sound that comes around obstacles")]
	public float pathVolume = 1.0f;

	private static readonly Dictionary<(string, bool), AudioClip> clips = new();
	private static SteamAudioManager instance;

	/// <summary>True while sound can be played.</summary>
	public static bool Ready => instance != null;

	// Before all sources and geometry.
	[Method(Order = -1000)]
	private void Init()
	{
		if (instance != null)
		{
			Log.ErrorLine("SteamAudioManager: the world already has one, the copy on \"{0}\" is ignored", node.Name);
			return;
		}
		try
		{
			Audio.Init();
			instance = this;
		}
		catch (Exception e) when (e is AudioException or DllNotFoundException)
		{
			Log.ErrorLine("SteamAudioManager: no sound, {0}", e.Message);
		}
	}

	// After all sources have moved.
	[Method(Order = 1000)]
	private void PostUpdate()
	{
		if (instance != this)
			return;

		Player listener = Game.PlayerListener ?? Game.Player;
		if (listener != null)
			Audio.SetListener(ToVector3(listener.WorldPosition),
				ToVector3(listener.GetWorldDirection(MathLib.AXIS.NZ)),
				ToVector3(listener.GetWorldDirection(MathLib.AXIS.Y)));

		Audio.MasterVolume = masterVolume;
		Audio.WallMuffling = wallMuffling;
		Audio.SetReverb(reverb, reverbVolume, (ReverbQuality)reverbQuality);
		Audio.SetPaths(paths, pathVolume);
		Audio.Update();
	}

	// After all sources and geometry.
	[Method(Order = 1000)]
	private void Shutdown()
	{
		if (instance != this)
			return;
		instance = null;
		clips.Clear();
		Audio.Shutdown();
	}

	/// <summary>Loads a sound once and reuses it. Returns null and logs an error if it cannot be loaded.</summary>
	public static AudioClip GetClip(string path, bool spatial)
	{
		if (!Ready || string.IsNullOrEmpty(path))
			return null;
		if (clips.TryGetValue((path, spatial), out AudioClip clip))
			return clip;

		// Through the engine's file system, so that sounds inside packages work too.
		var file = new File();
		if (!file.Open(path, "rb"))
		{
			Log.ErrorLine("SteamAudioManager: cannot open \"{0}\"", path);
			return null;
		}
		byte[] data = new byte[file.GetSize()];
		GCHandle pin = GCHandle.Alloc(data, GCHandleType.Pinned);
		file.Read(pin.AddrOfPinnedObject(), (ulong)data.Length);
		pin.Free();
		file.Close();

		try
		{
			clip = new AudioClip(data, spatial);
		}
		catch (AudioException e)
		{
			Log.ErrorLine("SteamAudioManager: \"{0}\": {1}", path, e.Message);
			return null;
		}
		clips.Add((path, spatial), clip);
		return clip;
	}

	internal static Vector3 ToVector3(vec3 v) => new(v.x, v.y, v.z);
#if UNIGINE_DOUBLE
	internal static Vector3 ToVector3(dvec3 v) => new((float)v.x, (float)v.y, (float)v.z);
#endif
}
