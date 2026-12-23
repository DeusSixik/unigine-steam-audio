using RakeAudio;
using Unigine;

/// <summary>
/// A box in which sound finds its way around obstacles: out of the next room through the door instead of the wall.
/// The node is the middle of the box. Put it around a building with the ground next to it, or around a tunnel;
/// both the listener and the sound must be inside a box. Needs SteamAudioGeometry on the walls and the floor.
/// </summary>
public partial class SteamAudioProbes : Component
{
	[Parameter(Tooltip = "Size of the box (m). The floor must be inside, the top just under the ceiling: points above it are wasted")]
	public vec3 size = new vec3(20.0f, 20.0f, 4.0f);

	[ParameterSlider(Min = 0.5f, Max = 5.0f, Tooltip = "Distance (m) between the points sound goes through. Every room and doorway needs some; the loading time grows quickly with their number, keep it under 1500")]
	public float spacing = 1.5f;

	[ParameterSlider(Min = 0.3f, Max = 3.0f, Tooltip = "Height (m) of the points above the floor, lower than the doorways")]
	public float height = 1.5f;

	[Parameter(Tooltip = "Draws the box and the points in the running game")]
	public bool show = false;

	private const int manyProbes = 1500;

	private AudioPathVolume volume;
	private int created;
	private bool reported;

	private void Init() => Create();

	private void Update()
	{
		// The points are known after the first update of the sound.
		if (volume != null && !reported && Game.Frame > created)
		{
			reported = true;
			int count = AudioPathVolume.Probes.Length;
			if (count == 0)
				Log.WarningLine("SteamAudioProbes on \"{0}\": no floor with SteamAudioGeometry in the box", node.Name);
			else if (count > manyProbes)
				Log.WarningLine("SteamAudioProbes: {0} points in all boxes took {1} ms, increase the spacing", count, AudioPathVolume.BakeMilliseconds);
		}
		if (!show || volume == null || !SteamAudioManager.Ready)
			return;
		Visualizer.Enabled = true;
		Visualizer.RenderBox(size, node.WorldTransform, vec4.GREEN);
		foreach (var probe in AudioPathVolume.Probes)
			Visualizer.RenderPoint3D(new vec3(probe.X, probe.Y, probe.Z), 0.1f, vec4.GREEN);
	}

	private void Shutdown() => Remove();

	protected override void OnEnable()
	{
		if (volume == null)
			Create();
	}

	protected override void OnDisable() => Remove();

	private void Create()
	{
		if (!SteamAudioManager.Ready)
			return;
		var transform = node.WorldTransform;
		var center = SteamAudioManager.ToVector3(node.WorldPosition);
		try
		{
			volume = new AudioPathVolume(center,
				SteamAudioManager.ToVector3(transform * new vec3(size.x, 0.0f, 0.0f)) - center,
				SteamAudioManager.ToVector3(transform * new vec3(0.0f, size.y, 0.0f)) - center,
				SteamAudioManager.ToVector3(transform * new vec3(0.0f, 0.0f, size.z)) - center,
				spacing, height);
			created = Game.Frame;
			reported = false;
		}
		catch (AudioException e)
		{
			Log.ErrorLine("SteamAudioProbes on \"{0}\": {1}", node.Name, e.Message);
		}
	}

	private void Remove()
	{
		if (SteamAudioManager.Ready)
			volume?.Dispose();
		volume = null;
	}
}
