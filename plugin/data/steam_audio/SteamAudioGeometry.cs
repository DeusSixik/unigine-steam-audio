using System;
using System.Collections.Generic;
using RakeAudio;
using Unigine;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// Makes the static and dynamic meshes and the landscape terrain of this node and its children block sound.
/// For walls, buildings, hills and large rocks; not for trees and grass. Needs a SteamAudioManager in the world.
/// </summary>
public partial class SteamAudioGeometry : Component
{
	// Same order as RakeAudio.AudioMaterial.
	public enum MATERIAL { GENERIC, WOOD, METAL, CONCRETE, ROCK, GROUND, GLASS }

	public MATERIAL material = MATERIAL.GENERIC;

	[Parameter(Tooltip = "For doors and other things that open a way for sound. Call Rebuild() from code when they move")]
	public bool movable = false;

	[ParameterSlider(Min = 0.5f, Max = 10.0f, Tooltip = "Landscape terrain only: distance (m) between the points where its height is taken. Smaller is more exact but slower to load")]
	public float terrainStep = 2.0f;

	// The simplified terrain is lowered by this much (m), so that it does not cover feet and sounds on the ground.
	private const float terrainSink = 0.3f;
	private const int maxTerrainPoints = 2_000_000;

	// A movable mesh is this much larger (m) on every side: sound would find the crack between a door and its frame.
	private const float seal = 0.05f;

	private AudioMesh mesh;

	private void Init() => Rebuild();

	private void Shutdown() => Remove();

	protected override void OnEnable()
	{
		if (mesh == null)
			Rebuild();
	}

	protected override void OnDisable() => Remove();

	/// <summary>Call after the node has moved, for example when a door has opened.</summary>
	public void Rebuild()
	{
		Remove();
		if (!SteamAudioManager.Ready)
			return;

		var vertices = new List<Vector3>();
		var indices = new List<int>();
		Collect(node, vertices, indices);
		if (indices.Count == 0)
		{
			Log.WarningLine("SteamAudioGeometry on \"{0}\": no meshes or terrain found", node.Name);
			return;
		}
		if (movable)
			Seal(vertices);
		try
		{
			mesh = new AudioMesh(vertices.ToArray(), indices.ToArray(), (AudioMaterial)material, movable);
		}
		catch (AudioException e)
		{
			Log.ErrorLine("SteamAudioGeometry on \"{0}\": {1}", node.Name, e.Message);
		}
	}

	private void Seal(List<Vector3> vertices)
	{
		foreach (var side in new[] { MathLib.AXIS.X, MathLib.AXIS.Y, MathLib.AXIS.Z })
		{
			Vector3 axis = SteamAudioManager.ToVector3(node.GetWorldDirection(side));
			float min = float.MaxValue, max = float.MinValue;
			foreach (Vector3 vertex in vertices)
			{
				float at = Vector3.Dot(vertex, axis);
				min = MathF.Min(min, at);
				max = MathF.Max(max, at);
			}
			float middle = (min + max) / 2, half = MathF.Max((max - min) / 2, 0.001f);
			for (int i = 0; i < vertices.Count; i++)
				vertices[i] += axis * ((Vector3.Dot(vertices[i], axis) - middle) / half * seal);
		}
	}

	private void Remove()
	{
		if (SteamAudioManager.Ready)
			mesh?.Dispose();
		mesh = null;
	}

	private void Collect(Node from, List<Vector3> vertices, List<int> indices)
	{
		if (!from.Enabled)
			return;
		if (from is ObjectMeshStatic obj)
			Add(obj, vertices, indices);
		else if (from is ObjectMeshDynamic dynamic)
			Add(dynamic, vertices, indices);
		else if (from is ObjectLandscapeTerrain)
			AddTerrain(vertices, indices);
		// The contents of a NodeReference are among its children.
		for (int i = 0; i < from.NumChildren; i++)
			Collect(from.GetChild(i), vertices, indices);
	}

	private static void Add(ObjectMeshStatic obj, List<Vector3> vertices, List<int> indices)
	{
		Mesh source = obj.GetMeshForceRAM();
		if (source == null)
			return;
		var transform = obj.WorldTransform;
		for (int s = 0; s < source.NumSurfaces; s++)
		{
			// Surfaces that only appear at a distance are simplified copies of the near ones.
			if (!obj.IsEnabled(s) || obj.GetMinVisibleDistance(s) > 0.0f)
				continue;
			int first = vertices.Count;
			int count = source.GetNumVertex(s);
			for (int i = 0; i < count; i++)
				vertices.Add(SteamAudioManager.ToVector3(transform * source.GetVertex(i, s)));
			count = source.GetNumCIndices(s);
			for (int i = 0; i < count; i++)
				indices.Add(first + source.GetCIndex(i, s));
		}
	}

	// Primitives made in the Editor are of this type.
	private static void Add(ObjectMeshDynamic obj, List<Vector3> vertices, List<int> indices)
	{
		int first = vertices.Count;
		var transform = obj.WorldTransform;
		for (int i = 0; i < obj.NumVertex; i++)
			vertices.Add(SteamAudioManager.ToVector3(transform * obj.GetVertex(i)));
		for (int s = 0; s < obj.NumSurfaces; s++)
		{
			if (!obj.IsEnabled(s) || obj.GetMinVisibleDistance(s) > 0.0f)
				continue;
			for (int i = obj.GetSurfaceBegin(s); i < obj.GetSurfaceEnd(s); i++)
				indices.Add(first + obj.GetIndex(i));
		}
	}

	private void AddTerrain(List<Vector3> vertices, List<int> indices)
	{
		// Layer maps shape the active terrain wherever they are in the world, not only as its children.
		var maps = new List<Node>();
		World.GetNodesByType((int)Node.TYPE.LANDSCAPE_LAYER_MAP, maps);
		vec2 min = new vec2(float.MaxValue), max = new vec2(float.MinValue);
		foreach (Node map in maps)
		{
			if (!map.Enabled)
				continue;
			var box = map.WorldBoundBox;
			min = new vec2(MathF.Min(min.x, (float)box.minimum.x), MathF.Min(min.y, (float)box.minimum.y));
			max = new vec2(MathF.Max(max.x, (float)box.maximum.x), MathF.Max(max.y, (float)box.maximum.y));
		}
		if (min.x >= max.x || min.y >= max.y)
			return;

		float step = MathF.Max(terrainStep, 0.5f);
		float smallest = MathF.Sqrt((max.x - min.x) * (max.y - min.y) / maxTerrainPoints);
		if (step < smallest)
		{
			Log.WarningLine("SteamAudioGeometry on \"{0}\": the terrain is too large for a step of {1} m, using {2} m", node.Name, step, smallest);
			step = smallest;
		}
		int columns = (int)MathF.Ceiling((max.x - min.x) / step) + 1;
		int rows = (int)MathF.Ceiling((max.y - min.y) / step) + 1;

		// One by one: a batch request does not tell where the holes are.
		var fetch = new LandscapeFetch { Uses = 0, UsesHeight = true, HolesEnabled = true };
		int first = vertices.Count;
		var ground = new bool[columns * rows];
		for (int y = 0; y < rows; y++)
			for (int x = 0; x < columns; x++)
			{
				vec2 position = new vec2(MathF.Min(min.x + x * step, max.x), MathF.Min(min.y + y * step, max.y));
				bool found = fetch.FetchForce(position);
				ground[y * columns + x] = found;
				vertices.Add(new Vector3(position.x, position.y, found ? fetch.Height - terrainSink : 0.0f));
			}
		fetch.Dispose();

		// No ground outside the maps and in holes made for caves and tunnels.
		for (int y = 0; y + 1 < rows; y++)
			for (int x = 0; x + 1 < columns; x++)
			{
				int a = y * columns + x, b = a + 1, c = a + columns, d = c + 1;
				if (ground[a] && ground[b] && ground[c] && ground[d])
					indices.AddRange([first + a, first + b, first + d, first + a, first + d, first + c]);
			}
	}
}
