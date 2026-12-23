using RakeAudio;
using Unigine;

/// <summary>Plays a sound from the node's position. Needs a SteamAudioManager in the world.</summary>
public partial class SteamAudioSource : Component
{
	[ParameterFile(Filter = ".ogg|.wav|.mp3|.flac", Tooltip = "Sound played on start and by Play()")]
	public string sound = "";

	public bool playOnStart = true;
	public bool loop = false;

	[ParameterSlider(Min = 0.0f, Max = 1.0f)]
	public float volume = 1.0f;

	[Parameter(Tooltip = "On: comes from the node, in mono. Off: plain stereo for wind, rain and music")]
	public bool spatial = true;

	[ParameterCondition(nameof(spatial), 1)]
	[Parameter(Tooltip = "Up to this distance (m) the sound keeps full volume, then it fades as 1/distance")]
	public float minDistance = 1.0f;

	[ParameterCondition(nameof(spatial), 1)]
	[Parameter(Tooltip = "Nodes with SteamAudioGeometry muffle this sound")]
	public bool occlusion = true;

	[ParameterCondition(nameof(spatial), 1)]
	[Parameter(Tooltip = "Size of the sounding object (m): larger gives a softer transition at corners")]
	public float occlusionRadius = 0.5f;

	[ParameterCondition(nameof(spatial), 1)]
	[ParameterSlider(Min = 0.0f, Max = 2.0f, Tooltip = "How much of this sound goes into the echo, 0 - none")]
	public float reverb = 1.0f;

	[ParameterCondition(nameof(spatial), 1)]
	[ParameterSlider(Min = 0.0f, Max = 2.0f, Tooltip = "How much of this sound goes around obstacles, 0 - none. Needs occlusion")]
	public float paths = 1.0f;

	private AudioSource source;

	public bool IsPlaying => Active && source.IsPlaying;

	/// <summary>1 = heard directly, 0 = completely behind geometry.</summary>
	public float Visibility => Active ? source.Visibility : 1.0f;

	/// <summary>Volume of the way around obstacles: 1 = as loud as the sound itself, 0 = there is no way.</summary>
	public float PathLoudness => Active ? source.PathLoudness : 0.0f;

	private bool Active => source != null && SteamAudioManager.Ready;

	private void Init()
	{
		if (!SteamAudioManager.Ready)
		{
			Log.ErrorLine("SteamAudioSource on \"{0}\": no working SteamAudioManager in the world", node.Name);
			return;
		}
		try
		{
			source = new AudioSource();
		}
		catch (AudioException e)
		{
			Log.ErrorLine("SteamAudioSource on \"{0}\": {1}", node.Name, e.Message);
			return;
		}
		if (playOnStart)
			Play();
	}

	private void PostUpdate()
	{
		if (Active)
			Apply();
	}

	private void Shutdown()
	{
		if (Active)
			source.Dispose();
		source = null;
	}

	protected override void OnEnable()
	{
		if (Active && playOnStart)
			Play();
	}

	protected override void OnDisable() => Stop();

	/// <summary>Plays the sound chosen in the Editor, from the beginning.</summary>
	public void Play() => Play(sound);

	/// <summary>Plays another sound instead of the current one, for example a random roar.</summary>
	public void Play(string path)
	{
		if (!Active)
			return;
		AudioClip clip = SteamAudioManager.GetClip(path, spatial);
		if (clip == null)
			return;
		Apply();
		source.Play(clip, loop);
	}

	public void Stop()
	{
		if (Active)
			source.Stop();
	}

	private void Apply()
	{
		source.Position = SteamAudioManager.ToVector3(node.WorldPosition);
		source.Volume = volume;
		source.MinDistance = minDistance;
		source.Reverb = reverb;
		source.Paths = paths;
		source.SetOcclusion(occlusion, occlusionRadius);
	}
}
