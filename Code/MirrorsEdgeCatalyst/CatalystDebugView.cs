using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// What the city's movers go by, drawn over the game in play (s&amp;box's debug overlay), each part on its own switch:
/// <list type="bullet">
/// <item><c>mec_debug_crowds</c>: the crowds' route networks (cars orange, people cyan, those who stand yellow), and for each member
/// the legs to the next two nodes it means to reach (white) and which way it heads (green).</item>
/// <item><c>mec_debug_navmesh</c>: the game's own navigation mesh, as the mount reads it (the triangles s&amp;box makes its navigation
/// from), not s&amp;box's generated one, which opening the editor's view would make anew.</item>
/// <item><c>mec_debug_paths</c>: where each enemy is going and the corners of its way there (green whole, red not whole).</item>
/// <item><c>mec_debug_triggers</c>: the area triggers of the lair, habitats and work spots (grey off, blue on, green with the player inside).</item>
/// </list>
/// All within <c>mec_debug_range</c> metres of the camera. Nothing of it is the game's; it is a view for finding faults.
/// <para>And for lights (user 2026-12-22): <c>mec_debug_light_clamp</c> dims every light brighter than the number given to that
/// brightness, keeping its colour; 0 is off and gives every light back its own. <c>mec_debug_lights</c> prints how bright the lights
/// are, to choose the number by. A light's brightness here is the largest of its colour's red, green and blue (s&amp;box keeps a light's
/// brightness in its colour). Every light counts, the sun too.</para>
/// </summary>
[Alias( "Catalyst.CatalystDebugView" )]
public sealed class CatalystDebugView : GameObjectSystem<CatalystDebugView>
{
	[ConVar( "mec_debug_crowds", Help = "Draw the crowd/boid route networks and where each member is heading" )] public static bool Crowds { get; set; }
	[ConVar( "mec_debug_navmesh", Help = "Draw the game's own navigation mesh near the camera" )] public static bool NavMesh { get; set; }
	[ConVar( "mec_debug_paths", Help = "Draw each enemy's path and target" )] public static bool Paths { get; set; }
	[ConVar( "mec_debug_triggers", Help = "Draw the lair/habitat area triggers and whether you are inside" )] public static bool Triggers { get; set; }
	[ConVar( "mec_debug_range", Help = "How far from the camera the debug view draws, metres" )] public static float Range { get; set; } = 100;
	[ConVar( "mec_debug_light_clamp", Help = "Dim every light brighter than this to this brightness (the largest of its colour's red, green and blue); 0 is off" )] public static float LightClamp { get; set; }

	const float Metre = MeshSetModelLoader.MetresToUnits;
	static Vector3 Sb( SysVec3 v ) => MeshSetModelLoader.ToSbox( v ) * Metre;

	public CatalystDebugView( Scene scene ) : base( scene )
	{
		Listen( Stage.FinishUpdate, 100, Draw, "Catalyst debug view" );
		Listen( Stage.FinishUpdate, 1000, ClampLights, "Catalyst light clamp" );
	}

	/// <summary>The lights the clamp has dimmed: each one's own colour, as whatever sets it last set it, and the colour it was given instead.</summary>
	readonly Dictionary<Light, (Color Own, Color Given)> dimmed = new();

	/// <summary>
	/// Last thing in the frame, after everything that sets a light's colour (the level's lamps, the club's beat and the sun in Update, the
	/// effects' lights at FinishUpdate 11): a colour set every frame is clamped as it is set, and one set once gets its own back when the
	/// clamp goes up or off. Nothing reads a light's colour back, so dimming it here changes nothing else. Only in play, never the edited scene.
	/// </summary>
	void ClampLights()
	{
		float limit = LightClamp;
		if ( limit <= 0 && dimmed.Count == 0 || !Game.IsPlaying || Scene.IsEditor ) return;
		foreach ( var light in Scene.GetAllComponents<Light>() )
		{
			var now = light.LightColor;
			bool known = dimmed.TryGetValue( light, out var was );
			var own = known && Same( now, was.Given ) ? was.Own : now;   // unchanged since it was dimmed: its own is the one kept; otherwise it was set anew
			float top = MathF.Max( own.r, MathF.Max( own.g, own.b ) );
			if ( limit > 0 && top > limit )
			{
				float k = limit / top; var given = new Color( own.r * k, own.g * k, own.b * k, own.a );
				if ( !Same( now, given ) ) light.LightColor = given;
				dimmed[light] = (own, given);
			}
			else if ( known )
			{
				dimmed.Remove( light );
				if ( Same( now, was.Given ) ) light.LightColor = own;
			}
		}
		foreach ( var gone in dimmed.Keys.Where( l => !l.IsValid() ).ToList() ) dimmed.Remove( gone );
	}

	static bool Same( Color a, Color b ) => a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

	/// <summary>How bright the lights in play are: how many, the brightest, where most of them lie, and the ten brightest by name.</summary>
	[ConCmd( "mec_debug_lights" )]
	public static void ListLights()
	{
		if ( Game.ActiveScene is not { } scene ) return;
		var view = scene.GetSystem<CatalystDebugView>();
		var all = scene.GetAllComponents<Light>().Select( l =>
		{
			var c = view is not null && view.dimmed.TryGetValue( l, out var d ) ? d.Own : l.LightColor;   // its own brightness, not the clamped one
			return (Light: l, Top: MathF.Max( c.r, MathF.Max( c.g, c.b ) ));
		} ).OrderByDescending( x => x.Top ).ToList();
		if ( all.Count == 0 ) { Log.Info( "Lights: none" ); return; }
		float At( double share ) => all[Math.Min( all.Count - 1, (int)(share * all.Count) )].Top;
		Log.Info( $"Lights: {all.Count}; brightest {all[0].Top:0.###}; the top 1% from {At( 0.01 ):0.###}, 10% from {At( 0.1 ):0.###}, half from {At( 0.5 ):0.###}; clamp {(LightClamp > 0 ? LightClamp.ToString( "0.###" ) : "off")}" );
		foreach ( var (l, top) in all.Take( 10 ) ) Log.Info( $"  {top,10:0.###}  {l.GetType().Name}  {l.GameObject?.Name}" );
	}

	void Draw()
	{
		if ( !Game.IsPlaying || Scene.Camera is not { } camera ) return;
		var eye = camera.WorldPosition; float range = MathF.Max( 5, Range ) * Metre; var draw = Scene.DebugOverlay;
		if ( Scene.GetSystem<CatalystNavigation>() is { } navigation ) navigation.Wanted = NavMesh;
		if ( Crowds ) DrawCrowds( draw, eye, range );
		if ( NavMesh ) DrawNavMesh( draw, eye, range );
		if ( Paths ) DrawPaths( draw, eye, range );
		if ( Triggers ) DrawTriggers( draw, eye, range );
	}

	// ---- crowds

	readonly List<Vector3> points = new(); readonly List<int> pairs = new();
	void Flush( DebugOverlaySystem draw, Color color ) { Lines( draw, points, pairs, color ); points.Clear(); pairs.Clear(); }
	/// <summary>Line segments between pairs of points, one line each (the batched call is not open to game code in this s&amp;box).</summary>
	static void Lines( DebugOverlaySystem draw, IReadOnlyList<Vector3> at, IReadOnlyList<int> pairs, Color color ) { for ( int i = 0; i + 1 < pairs.Count; i += 2 ) draw.Line( at[pairs[i]], at[pairs[i + 1]], color ); }
	void Segment( Vector3 a, Vector3 b ) { pairs.Add( points.Count ); points.Add( a ); pairs.Add( points.Count ); points.Add( b ); }

	void DrawCrowds( DebugOverlaySystem draw, Vector3 eye, float range )
	{
		if ( Scene.GetAllComponents<CatalystLevel>().FirstOrDefault()?.CrowdView is not { } crowds ) return;
		var lift = Vector3.Up * 0.1f * Metre;
		foreach ( var (flow, extent, simulation) in crowds.Flows )
		{
			if ( extent.Grow( range ).Contains( eye ) is false ) continue;
			var color = flow.Vehicles ? Color.Orange : flow.Stands ? Color.Yellow : Color.Cyan;
			// the network: each node to those it leads on to, a small cross at each node
			for ( int i = 0; i < flow.Nodes.Length; i++ )
			{
				var node = flow.Nodes[i]; var at = Sb( node.Position ) + lift; if ( at.Distance( eye ) > range ) continue;
				float cross = 0.3f * Metre; Segment( at - Vector3.Forward * cross, at + Vector3.Forward * cross ); Segment( at - Vector3.Left * cross, at + Vector3.Left * cross );
				foreach ( var (to, weight) in node.Next ) if ( weight > 0 && to >= 0 && to < flow.Nodes.Length ) { var b = Sb( flow.Nodes[to].Position ) + lift; Segment( at, Vector3.Lerp( at, b, 0.95f ) ); }
			}
			Flush( draw, color.WithAlpha( 0.6f ) );
			if ( simulation is null ) continue;
			// the members: the next two nodes they mean to reach, and their heading
			foreach ( var m in simulation.Members )
			{
				if ( !m.Present ) continue; var at = Sb( m.Position ) + Vector3.Up * 0.5f * Metre; if ( at.Distance( eye ) > range ) continue;
				var from = at;
				foreach ( int n in new[] { m.To, m.Then } ) { if ( n < 0 || n >= flow.Nodes.Length ) break; var b = Sb( flow.Nodes[n].Position ) + lift; Segment( from, b ); from = b; }
			}
			Flush( draw, Color.White.WithAlpha( 0.5f ) );
			foreach ( var m in simulation.Members )
			{
				if ( !m.Present ) continue; var at = Sb( m.Position ) + Vector3.Up * 0.5f * Metre; if ( at.Distance( eye ) > range ) continue;
				Segment( at, at + MeshSetModelLoader.ToSbox( m.Heading ).Normal * 1.5f * Metre );
			}
			Flush( draw, Color.Green );
		}
	}

	// ---- the game's navigation mesh

	sealed class Drawn { public BBox Box; public Vector3[] Corners; public int[] Edges; }
	readonly Dictionary<NavigationMesh.Piece, Drawn> pieces = new(); NavigationMesh known;

	void DrawNavMesh( DebugOverlaySystem draw, Vector3 eye, float range )
	{
		if ( Scene.GetSystem<CatalystNavigation>()?.Mesh is not { } mesh ) { draw.ScreenText( new Vector2( 20, 20 ), "Catalyst navigation mesh: reading..." ); return; }
		if ( mesh != known ) { pieces.Clear(); known = mesh; }
		var lift = Vector3.Up * 0.05f * Metre; int left = 20000;   // lines a frame at most
		foreach ( var piece in mesh.Pieces )
		{
			if ( !pieces.TryGetValue( piece, out var d ) )
			{
				var corners = piece.Corners.Select( c => Sb( c ) + lift ).ToArray(); var edges = new HashSet<(int, int)>();
				for ( int i = 0; i + 2 < piece.Triangles.Count; i += 3 ) for ( int k = 0; k < 3; k++ ) { int a = piece.Triangles[i + k], b = piece.Triangles[i + (k + 1) % 3]; edges.Add( a < b ? (a, b) : (b, a) ); }
				pieces[piece] = d = new Drawn { Box = BBox.FromPoints( new[] { Sb( piece.Min ), Sb( piece.Max ) } ), Corners = corners, Edges = edges.SelectMany( e => new[] { e.Item1, e.Item2 } ).ToArray() };
			}
			if ( !d.Box.Grow( range ).Contains( eye ) || d.Edges.Length == 0 ) continue;
			for ( int i = 0; i + 1 < d.Edges.Length && left > 0; i += 2 )
			{
				var a = d.Corners[d.Edges[i]]; if ( a.Distance( eye ) > range ) continue;
				draw.Line( a, d.Corners[d.Edges[i + 1]], Color.Magenta.WithAlpha( 0.5f ) ); left--;
			}
		}
	}

	// ---- enemies' ways

	void DrawPaths( DebugOverlaySystem draw, Vector3 eye, float range )
	{
		foreach ( var enemy in Scene.GetAllComponents<CatalystEnemy>() )
		{
			if ( enemy.WorldPosition.Distance( eye ) > range ) continue;
			var (corners, target, whole) = enemy.Planned; var lift = Vector3.Up * 0.2f * Metre; var color = whole ? Color.Green : Color.Red;
			var line = new List<Vector3> { enemy.WorldPosition + lift }; line.AddRange( corners.Select( c => c + lift ) );
			if ( line.Count > 1 ) draw.Line( line, color );
			foreach ( var c in corners ) draw.Sphere( new Sphere( c + lift, 0.1f * Metre ), color );
			if ( target is { } t ) { draw.Sphere( new Sphere( t + lift, 0.3f * Metre ), color ); if ( corners.Count == 0 ) draw.Text( enemy.WorldPosition + Vector3.Up * 2.2f * Metre, "no way", 14, TextFlag.Center, Color.Red ); }
		}
	}

	// ---- triggers of the lair, habitats and work spots

	static readonly int[] Box = [0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7];

	void DrawTriggers( DebugOverlaySystem draw, Vector3 eye, float range )
	{
		foreach ( var h in Scene.GetAllComponents<CatalystHabitats>() )
		{
			if ( h.Graph is not { } graph ) continue;
			foreach ( var (trigger, on, inside, shapes) in graph.Triggers() )
			{
				var color = inside ? Color.Green : on ? Color.Cyan : Color.Gray.WithAlpha( 0.4f );
				foreach ( var (at, half, centre, radius) in shapes )
				{
					Vector3 W( SysVec3 local ) => Sb( SysVec3.Transform( local, at ) );
					if ( half is { } e )
					{
						var c = new Vector3[8]; for ( int i = 0; i < 8; i++ ) c[i] = W( new SysVec3( (i & 1) == 0 ? -e.X : e.X, (i & 2) == 0 ? -e.Y : e.Y, (i & 4) == 0 ? -e.Z : e.Z ) );
						if ( c[0].Distance( eye ) > range ) continue;
						Lines( draw, c, Box, color );
						draw.Text( W( SysVec3.Zero ), $"{trigger.In.Name} {(on ? "on" : "off")}{(inside ? ", inside" : "")}", 12, TextFlag.Center, color );
					}
					else
					{
						var middle = W( centre ); if ( middle.Distance( eye ) > range ) continue;
						draw.Sphere( new Sphere( middle, radius * Metre ), color );
						draw.Text( middle, $"{trigger.In.Name} {(on ? "on" : "off")}{(inside ? ", inside" : "")}", 12, TextFlag.Center, color );
					}
				}
			}
		}
	}
}
