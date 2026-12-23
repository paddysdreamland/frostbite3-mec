using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Somewhere to walk for NPCs in a Catalyst city, any NPCs: the game's own navigation mesh (<see cref="NavigationMesh"/>). Its areas stand as
/// ground in a physics world of their own that nothing else is in, and s&amp;box makes its navigation from that instead of from the city,
/// square by square around whoever needs it. So it is whole wherever the player is, and people go where the game lets them: not
/// onto every pipe and ledge that would hold them.
/// </summary>
[Alias( "Catalyst.CatalystNavigation" )]
public sealed class CatalystNavigation : GameObjectSystem<CatalystNavigation>
{
	const float Tile = 1024, Metre = MeshSetModelLoader.MetresToUnits; const int Around = 3;   // squares of s&box's, and how many on each side of an NPC
	readonly HashSet<(int X, int Y)> made = new(); readonly Dictionary<(int X, int Y), Task> making = new(); TimeUntil next;
	PhysicsWorld ground; Task<NavigationMesh> reading; NavigationMesh mesh; Task<List<PathLink>> linking; List<Link> links;

	/// <summary>
	/// A vault or a ledge of the game's (<see cref="PathLink"/>), in s&amp;box's units: the obstacle's near edge from the side the link starts on (A),
	/// the floor heights of both sides, and how deep the obstacle is. Where it is crossed and where it is stood on before and after is found along the
	/// edge when it is used, on the map as it is there then: as the game's own pathfinder finds its ends (MaxSnapDist).
	/// </summary>
	internal sealed class Link
	{
		public PathLink Data; public Vector3 From, To, Along, Across; public float Length, FloorA, FloorB, Depth; public bool AtoB, BtoA;
		public Vector3 Middle => From + Along * Length * 0.5f;
		/// <summary>When it was last found not to fit the map there; tried again later.</summary>
		public RealTimeSince Failed = 100;
	}

	/// <summary>The links near a way from one place to another, the most promising first: those it would take the least going round for.</summary>
	internal IEnumerable<Link> LinksNear( Vector3 from, Vector3 to, float reach )
	{
		if ( links is null ) return [];
		float straight = (to - from).WithZ( 0 ).Length;
		return links.Where( l => l.Failed > 5 && (l.Middle - from).WithZ( 0 ).Length < reach )
			.Select( l => (Link: l, Round: (l.Middle - from).WithZ( 0 ).Length + (to - l.Middle).WithZ( 0 ).Length - straight) ).Where( x => x.Round < reach ).OrderBy( x => x.Round ).Select( x => x.Link );
	}

	/// <summary>How many links the city has, once read.</summary>
	internal int Links => links?.Count ?? 0;

	static List<Link> Place( List<PathLink> read )
	{
		var result = new List<Link>();
		foreach ( var p in read )
		{
			if ( !p.Active ) continue;
			var a = MeshSetModelLoader.ToSbox( p.LineStart ) * Metre; var b = MeshSetModelLoader.ToSbox( p.LineEnd ) * Metre; var along = (b - a).WithZ( 0 );
			// the side it starts from is where its first point is (the first edge's points, or the first end)
			var first = MeshSetModelLoader.ToSbox( p.Points.Length == 4 ? (p.Points[0] + p.Points[1]) * 0.5f : p.Points[0] ) * Metre;
			if ( along.Length < 1 ) { var both = (MeshSetModelLoader.ToSbox( p.Points[^1] ) * Metre - first).WithZ( 0 ); along = new Vector3( -both.y, both.x, 0 ); if ( along.Length < 1 ) continue; a -= along.Normal * 8; along = along.Normal * 16; }
			var across = new Vector3( along.y, -along.x, 0 ).Normal; if ( Vector3.Dot( first - a, across ) > 0 ) across = -across;
			result.Add( new Link { Data = p, From = a.WithZ( a.z ), To = a + along, Along = along.Normal, Length = along.Length, Across = across, FloorA = p.ForwardHeight * Metre, FloorB = p.BackwardHeight * Metre, Depth = p.Depth * Metre, AtoB = p.Forward, BtoA = p.Backward } );
		}
		return result;
	}

	public CatalystNavigation( Scene scene ) : base( scene ) => Listen( Stage.StartUpdate, 10, Update, "Catalyst navigation" );

	/// <summary>Asked for by the debug view (CatalystDebugView): the game's mesh is read even with no NPC about, and nothing else is done with it then.</summary>
	internal bool Wanted;
	/// <summary>The game's navigation mesh once read, for the debug view; null before.</summary>
	internal NavigationMesh Mesh => mesh is { Pieces.Count: > 0 } ? mesh : null;

	/// <summary>Areas of the game's navigation mesh in use, 0 for none.</summary>
	public int Areas => ground is null ? 0 : mesh.Areas;

	/// <summary>Whether a place has its navigation already, so that not finding any there means there is none.</summary>
	public bool Knows( Vector3 at ) => ground is not null && made.Contains( Square( at ) );

	static (int X, int Y) Square( Vector3 p ) => ((int)MathF.Floor( p.x / Tile ), (int)MathF.Floor( p.y / Tile ));
	static Vector3 Middle( (int X, int Y) s ) => new( (s.X + 0.5f) * Tile, (s.Y + 0.5f) * Tile, 0 );

	void Update()
	{
		if ( !next || !Networking.IsHost ) return; next = 0.2f;
		if ( Scene.GetAllComponents<CatalystLevel>().FirstOrDefault() is not { Level: { } level } ) return;
		var npcs = Scene.GetAllComponents<Sandbox.Npcs.BaseNpc>().ToList(); if ( npcs.Count == 0 && !Wanted ) return;
		if ( reading is null ) { if ( Directory.Get( CatalystMount.MountIdent ) is CatalystMount { Frostbite: { } fs } ) { reading = Background.Run( () => NavigationMesh.Read( fs, level ) ); linking = Background.Run( () => PathLink.Read( fs, level ) ); } return; }
		if ( links is null && linking is { IsCompleted: true } ) { links = linking.IsCompletedSuccessfully ? Place( linking.Result ) : new(); Log.Info( $"Catalyst: {links.Count} path links (vaults, ledges) for enemies" ); }
		if ( !reading.IsCompleted ) return;
		if ( reading.IsFaulted ) { if ( mesh is null ) { mesh = new(); Log.Warning( $"Catalyst: {reading.Exception?.InnerException?.Message}" ); } return; }
		if ( (mesh ??= reading.Result) is null || mesh.Pieces.Count == 0 ) return;
		if ( npcs.Count == 0 ) return;   // read for the debug view only: nothing to make navigation for
		if ( ground is null ) Lay();

		var nav = Scene.NavMesh; var wanted = new HashSet<(int X, int Y)>(); var ask = new List<((int X, int Y) At, int Far)>();
		foreach ( var npc in npcs )
		{
			var here = Square( npc.WorldPosition );
			for ( int x = -Around; x <= Around; x++ ) for ( int y = -Around; y <= Around; y++ ) { var at = (here.X + x, here.Y + y); if ( wanted.Add( at ) && !made.Contains( at ) && !making.ContainsKey( at ) ) ask.Add( (at, x * x + y * y) ); }
		}
		foreach ( var (at, task) in making.Where( m => m.Value.IsCompleted ).ToList() ) { making.Remove( at ); made.Add( at ); }
		// the nearest first, a few at a time
		foreach ( var (at, _) in ask.OrderBy( a => a.Far ).Take( Math.Max( 0, 6 - making.Count ) ) ) making[at] = nav.GenerateTile( ground, Middle( at ) );
		foreach ( var at in made.Where( a => !wanted.Contains( a ) ).ToList() )
			if ( npcs.All( n => { var here = Square( n.WorldPosition ); return Math.Max( Math.Abs( here.X - at.X ), Math.Abs( here.Y - at.Y ) ) > Around + 3; } ) ) { made.Remove( at ); nav.UnloadTile( Middle( at ) ); }
	}

	void Lay()
	{
		ground = new PhysicsWorld();
		foreach ( var piece in mesh.Pieces )
			new PhysicsBody( ground ) { BodyType = PhysicsBodyType.Static }.AddMeshShape( piece.Corners.Select( c => MeshSetModelLoader.ToSbox( c ) * Metre ).ToList(), piece.Triangles );
		var nav = Scene.NavMesh;
		nav.DeferGeneration = true; nav.CustomBounds = true; nav.Bounds = BBox.FromPositionAndSize( Vector3.Zero, 500_000 );
		nav.AgentRadius = 1;             // the areas keep their distance from walls already
		nav.AgentMaxSlope = 60; nav.AgentStepSize = mesh.Step * Metre * 1.5f; nav.AgentHeight = mesh.Height * Metre;
		nav.GenerateLinks = false;       // it would find jumps through walls, which are not in there; the game has its own list of those
		if ( !nav.IsEnabled ) nav.IsEnabled = true;
		// what the scene had made of the few things that stood there when it started
		nav.UnloadTiles( BBox.FromPositionAndSize( Vector3.Zero, 200_000 ) );
		Log.Info( $"Catalyst: navigation from the game's own mesh: {mesh.Areas} areas in {mesh.Pieces.Count} pieces" );
	}

	public override void Dispose() { ground?.Delete(); ground = null; base.Dispose(); }
}
