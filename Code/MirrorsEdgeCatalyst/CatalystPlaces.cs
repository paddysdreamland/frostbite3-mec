using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Where players start, and where they die. Every fast travel point of the game is a spawn point, with a floor of its own that
/// holds whoever arrives until the district has streamed in; and the districts' own kill volumes are hurt triggers.
/// </summary>
public sealed class CatalystPlaces
{
	const float Metre = MeshSetModelLoader.MetresToUnits;

	/// <summary>
	/// Where the city starts you: empty for any of the game's fast travel points, a different one each load; part of a name
	/// ("anchor", "downtown 3", "november") to stay with those; "start" for the level's own first start point.
	/// </summary>
	[ConVar( "mec_spawn", Saved = true )]
	public static string SpawnAt { get; set; } = "";

	/// <summary>
	/// The game's kill volumes: the gaps and shafts, and the city's whole floor. The streets have no collision, so without
	/// these a fall between the buildings never ends.
	/// </summary>
	[ConVar( "mec_kill_zones", Saved = true )]
	public static bool KillZones { get; set; } = true;

	sealed class Place { public string Name; public Transform At; public SpawnPoint Spawn; public GameObject Floor; }

	readonly Scene scene;
	readonly List<Place> places = new();
	readonly GameObject zones;
	Place first;
	bool open;
	RealTimeUntil next = 0;
	static string last;

	/// <summary>The district this load fills before the player arrives; null when the level has no fast travel points.</summary>
	public Vector3? Start => first?.At.Position;
	public string StartName => first?.Name;
	public int KillShapes { get; private set; }

	internal CatalystPlaces( Scene scene, GameObject parent, List<(string Name, Transform At)> points, List<KillVolume> kills )
	{
		this.scene = scene;
		string wish = (SpawnAt ?? "").Trim();
		if ( points.Count > 0 && !wish.Equals( "start", StringComparison.OrdinalIgnoreCase ) )
		{
			var chosen = points.Where( p => p.Name.Contains( wish, StringComparison.OrdinalIgnoreCase ) ).ToList();
			if ( chosen.Count == 0 ) { Log.Warning( $"Catalyst: no fast travel point called \"{wish}\"; there are {string.Join( ", ", points.Select( p => p.Name ) )}" ); chosen = points; }
			var root = new GameObject( parent, true, "spawn points" ) { NetworkMode = NetworkMode.Never };
			foreach ( var (name, at) in chosen ) places.Add( MakePlace( root, name, at ) );
			var fresh = places.Where( p => p.Name != last ).ToList();
			first = fresh.Count > 0 ? fresh[Random.Shared.Next( fresh.Count )] : places[0];
			last = first.Name;
			// The gamemode may take any spawn point that is enabled: until the first player is in, only the district being
			// filled. (Priority says the same to a gamemode that asks for it.)
			foreach ( var p in places ) { p.Spawn.Enabled = p == first; p.Spawn.Priority = p == first ? 1 : 0; }
			Log.Info( $"Catalyst: starting at {first.Name}; spawn points: {string.Join( ", ", places.Select( p => p.Name ) )}" );
		}

		zones = new GameObject( parent, KillZones, "kill zones" ) { NetworkMode = NetworkMode.Never };
		foreach ( var k in kills ) MakeZone( k );
	}

	static Place MakePlace( GameObject root, string name, Transform at )
	{
		var go = new GameObject( root, true, name ) { NetworkMode = NetworkMode.Never, WorldTransform = new Transform( at.Position + Vector3.Up * Metre * 0.3f, at.Rotation ) };
		// Its top is a hand above where the game has the player stand: the real floors lie from 0.1 m above that to 0.5 m
		// below, so when this one goes nobody is stuck in the real one.
		var floor = new GameObject( go, true, "floor until the district stands" ) { NetworkMode = NetworkMode.Never, WorldPosition = at.Position + Vector3.Up * Metre * (0.15f - 0.25f), WorldRotation = Rotation.Identity };
		var box = floor.AddComponent<BoxCollider>();
		box.Scale = new Vector3( 30, 30, 0.5f ) * Metre;
		box.Static = true;
		return new Place { Name = name, At = at, Spawn = go.AddComponent<SpawnPoint>(), Floor = floor };
	}

	void MakeZone( KillVolume k )
	{
		string name = "kill zone " + k.World[(k.World.LastIndexOf( '/' ) + 1)..];
		if ( k.Outline is null )
		{
			var m = k.Transform;
			var up = MeshSetModelLoader.ToSbox( new( m.M21, m.M22, m.M23 ) ).Normal; var forward = MeshSetModelLoader.ToSbox( new( m.M31, m.M32, m.M33 ) ).Normal;
			var go = new GameObject( zones, true, name ) { NetworkMode = NetworkMode.Never, WorldPosition = MeshSetModelLoader.ToSbox( m.Translation ) * Metre, WorldRotation = Rotation.LookAt( forward, up ) };
			var box = go.AddComponent<BoxCollider>();
			box.Scale = new Vector3( k.HalfExtents.Z, k.HalfExtents.X, k.HalfExtents.Y ) * 2 * Metre;
			Hurt( go, box );
			return;
		}
		float bottom = k.Outline.Min( p => p.Y );
		foreach ( var (a, b, c) in KillVolume.Triangles( k.Outline ) )
		{
			var go = new GameObject( zones, true, name ) { NetworkMode = NetworkMode.Never };
			var hull = go.AddComponent<HullCollider>( false );
			hull.Type = HullCollider.PrimitiveType.Points;
			var middle = (a + b + c) / 3; middle.Y = bottom;
			go.WorldPosition = MeshSetModelLoader.ToSbox( middle ) * Metre;
			hull.Points = new[] { a, b, c }.SelectMany( p => new[] { 0, k.Height }.Select( h => MeshSetModelLoader.ToSbox( new( p.X - middle.X, h, p.Z - middle.Z ) ) * Metre ) ).ToList();
			hull.Enabled = true;
			Hurt( go, hull );
		}
	}

	void Hurt( GameObject go, Collider collider )
	{
		collider.Static = true;
		collider.IsTrigger = true;
		var hurt = go.AddComponent<TriggerHurt>();
		hurt.Damage = 10000; hurt.Rate = 0.25f;   // the game's volumes kill outright
		hurt.Include.Add( "player" ); hurt.Include.Add( "npc" );
		KillShapes++;
	}

	/// <summary>Every frame: open the other spawn points once someone is in, and swap each place's own floor for the real one.</summary>
	public void Update()
	{
		if ( !next ) return;
		next = 0.2f;
		if ( zones.IsValid() && zones.Enabled != KillZones ) zones.Enabled = KillZones;

		if ( !open && first is not null && scene.GetAllComponents<PlayerController>().Any() )
		{
			open = true;
			foreach ( var p in places ) { if ( !p.Spawn.IsValid() ) continue; p.Spawn.Priority = 0; p.Spawn.Enabled = true; }
		}
		foreach ( var p in places )
		{
			if ( !p.Floor.IsValid() ) continue;
			var ground = scene.Trace.Ray( p.At.Position + Vector3.Up * Metre, p.At.Position - Vector3.Up * Metre ).IgnoreGameObjectHierarchy( p.Floor ).IgnoreDynamic().WithoutTags( "player" ).Run();
			bool stands = ground.Hit;
			if ( p.Floor.Enabled == stands ) p.Floor.Enabled = !stands;
		}
	}
}
