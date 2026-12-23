using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Navigation;

namespace Frostbite3.MirrorsEdgeCatalyst;

// How it gets about. s&box's own way of moving NPCs jumps over gaps, climbs ladders and gives the body to the physics whenever it can,
// so that anybody can push it. Catalyst's people do none of that (user, 2026-12-17). So only the map of where one can walk is
// s&box's; the rest is here: the way there, the steps, the floor, the walls, falling, and standing on something that moves.
// The way is only what it steers by. What moves it is the animation, and that goes where the body faces (user, 2026-12-17: nobody runs
// sideways in an animation for running ahead).
public sealed partial class CatalystEnemy
{
	readonly List<Vector3> path = new(); int corner; Vector3? target; float within, pacing; Vector3 going, drop, groundWas; GameObject ground; TimeUntil replan; TimeSince hindered, inAir; bool air; Rigidbody hull;

	/// <summary>Nothing under its feet.</summary>
	public new bool IsAirborne => air;
	/// <summary>It is on its way somewhere, and there is a way.</summary>
	bool OnItsWay => target is not null && corner < path.Count;

	/// <summary>Metres: how thick it is, how high it can step up, and how far down it still counts as a step.</summary>
	const float Girth = 0.3f, StepUp = 0.6f, StepDown = 0.8f;

	SceneTrace Clear( SceneTrace t, params string[] but ) => (with.IsValid() ? t.IgnoreGameObjectHierarchy( with.GameObject ) : t).IgnoreGameObjectHierarchy( GameObject ).WithoutTags( ["trigger", "ragdoll", "debris", "playerclip", .. but] );
	SceneTraceResult Floor( Vector3 at ) => Down( at, StepUp, StepDown );

	/// <summary>
	/// The ground under a place, from so many metres above it to so many below. Catalyst's people are capsules 0.2 m round (CapsuleCollisionComponentData): a gap
	/// narrower than that they stand over, on both its edges, and do not drop into (the user, 2026-12-18). So where nothing is under the middle, around it
	/// within that is looked too: with ground on two opposite sides it stands on the higher. Ground on one side only is an edge it has gone over.
	/// </summary>
	SceneTraceResult Down( Vector3 at, float above, float below )
	{
		SceneTraceResult Ray( Vector3 from ) => Clear( Scene.Trace.Ray( from + Vector3.Up * above * Metre, from - Vector3.Up * below * Metre ), "npc", "player" ).Run();
		var middle = Ray( at ); if ( middle.Hit && !middle.StartedSolid ) return middle;
		Span<int> found = stackalloc int[8]; var round = new SceneTraceResult[8]; SceneTraceResult best = middle; bool held = false;
		for ( int i = 0; i < 8; i++ ) { round[i] = Ray( at + Rotation.FromYaw( i * 45 ).Forward * Round * Metre ); found[i] = round[i].Hit && !round[i].StartedSolid ? 1 : 0; }
		for ( int i = 0; i < 4; i++ ) if ( found[i] == 1 && found[i + 4] == 1 ) { held = true; foreach ( var r in new[] { round[i], round[i + 4] } ) if ( !best.Hit || best.StartedSolid || r.EndPosition.z > best.EndPosition.z ) best = r; }
		// one that starts inside something has found no floor: with it, whoever stood in a pit by a wall rose up through the wall (seen 2026-12-18)
		return held ? best : middle.StartedSolid ? default : middle;
	}
	/// <summary>Metres from its middle to its side, as the game's capsule has it.</summary>
	const float Round = 0.2f;

	// ---- the way there ----

	/// <summary>Sets off for a place. False if there is no way all the way there: then it stays where it is, as in Catalyst (the user, 2026-12-17).</summary>
	bool GoTo( Vector3 to, float near ) { bool other = target is not { } t || t.Distance( to ) > 0.4f * Metre; (target, within) = (to, near); if ( other || replan ) Plan(); return whole; }
	bool whole;
	/// <summary>For the debug view (CatalystDebugView): the corners still ahead, where it means to go, and whether the way there is whole.</summary>
	internal (IReadOnlyList<Vector3> Corners, Vector3? Target, bool Whole) Planned => (path.Skip( corner ).ToList(), target, whole);
	void Halt() { if ( going.Length > 10 ) { coasts = going; halted = 0; } target = null; path.Clear(); corner = 0; going = default; linkAt = -1; crossLink = null; closedIn = false; }
	/// <summary>How fast it went until it was told to stop, and when that was.</summary>
	Vector3 coasts; TimeSince halted = 100;
	/// <summary>Metres still to go.</summary>
	float Left { get { if ( !OnItsWay ) return 0; float far = (path[corner] - WorldPosition).WithZ( 0 ).Length; for ( int i = corner + 1; i < path.Count; i++ ) far += path[i].Distance( path[i - 1] ); return far / Metre; } }

	void Plan()
	{
		replan = 1; hindered = 0; if ( target is not { } to ) { path.Clear(); corner = 0; whole = false; return; }
		var found = Route( to );
		// while somebody jumps, or a piece of the map is just being made, there is none for a moment: that does not stop it
		if ( found is null && path.Count > corner && since < 0.6f ) { replan = 0.15f; return; }
		path.Clear(); corner = 0; whole = found is not null; (linkAt, crossLink) = found is not null ? (routeAt, routeLink) : (-1, null); closedIn = false; if ( found is not null ) { path.AddRange( found ); since = 0; }
	}
	TimeSince since = 100;

	/// <summary>The whole way to a place, or null if there is none. What only leads part of the way is none: nobody of them goes as far as the edge and stands there.</summary>
	List<Vector3> Route( Vector3 to )
	{
		(routeLink, routeAt) = (null, -1);
		if ( !again ) return null;        // it has just found that it cannot get on
		// whoever is in the air is where he will come down
		if ( Past( Scene.Trace.Ray( to + Vector3.Up * 0.3f * Metre, to + Vector3.Down * 3.5f * Metre ) ).Run() is { Hit: true, StartedSolid: false } under ) to = under.EndPosition;
		var nav = Scene.NavMesh; if ( !nav.IsEnabled ) return Afoot( WorldPosition, to );       // no map at all: some other game's level
		// where the map alone leads nowhere, perhaps over a vault or a ledge of the game's (CatalystEnemy.Links); and where it leads a long way round,
		// over one if that is a good deal shorter (the game's pathfinder has the links in its graph and takes the shortest; ours: a third shorter)
		var plain = WayOn( WorldPosition, to, true ); if ( plain is null ) return ViaLink( to );
		float straight = (to - WorldPosition).Length, round = Length( WorldPosition, plain );
		if ( round > straight * 1.6f + 8 * Metre && ViaLink( to ) is { } over && Length( WorldPosition, over ) < round * 0.67f ) return over;
		(routeLink, routeAt) = (null, -1); return plain;
	}

	/// <summary>The whole way over the map from where it stands (own), or from a place on the map, to another; null if there is none.</summary>
	List<Vector3> WayOn( Vector3 start, Vector3 to, bool own )
	{
		var nav = Scene.NavMesh;
		if ( nav.GetClosestPoint( to, 1.5f * Metre ) is not { } end || MathF.Abs( end.z - to.z ) > Coarse || nav.GetClosestPoint( start, (own ? 3 : 0.8f) * Metre ) is not { } begin ) return null;
		// the game's pathfinder looks three metres about for somewhere to begin (MaxSampleDistance)
		var found = new List<Vector3>(); var from = begin; if ( own && !OnMap( begin ) ) { if ( !Unbarred( WorldPosition, begin ) ) return null; found.Add( begin ); }
		if ( nav.CalculatePath( new CalculatePathRequest { Start = from, Target = end } ) is not { Status: NavMeshPathStatus.Complete } way ) return null;
		foreach ( var p in way.Points )
		{
			if ( !Walkable( nav, from, p.Position ) ) return null;        // here it would have to jump or climb
			if ( p.Position.WithZ( 0 ).Distance( from.WithZ( 0 ) ) > 0.1f * Metre ) found.Add( p.Position ); from = p.Position;
		}
		return (from - end).WithZ( 0 ).Length > 0.6f * Metre ? null : found;
	}

	/// <summary>Whether it stands at a place of the map.</summary>
	bool OnMap( Vector3 place ) => (place - WorldPosition).WithZ( 0 ).Length < 0.5f * Metre && MathF.Abs( place.z - WorldPosition.z ) < Coarse;
	/// <summary>How far above or below itself something may stand and still be on the map. The game's own is exact; in those s&amp;box makes a whole flight of stairs is one slope, up to 1.8 m under the steps (measured 2026-12-17).</summary>
	float Coarse => (Scene.GetSystem<CatalystNavigation>()?.Areas > 0 ? 1.2f : 2.2f) * Metre;
	/// <summary>Past everybody, also whom it is after.</summary>
	SceneTrace Past( SceneTrace t ) { t = Clear( t, "npc", "player" ); return enemy.IsValid() ? t.IgnoreGameObjectHierarchy( enemy.Root ) : t; }

	bool barred; TimeUntil asks, again; TimeSince reached = 100;

	/// <summary>Whether there is a way to whom it fights, or to where it has seen them last. Without one it does not move at all.</summary>
	bool Reachable()
	{
		if ( !asks || enemy is null ) return !barred; asks = Scene.NavMesh.IsEnabled ? 0.35f : 1; if ( Route( sensed < 1 ? enemy.WorldPosition : seenAt ) is not null ) reached = 0; barred = reached > 0.6f; return !barred;
	}

	/// <summary>Whether there is ground all the way from one corner to the next. A link for jumping or a ladder has none.</summary>
	static bool Walkable( NavMesh nav, Vector3 a, Vector3 b )
	{
		float flat = (b - a).WithZ( 0 ).Length / Metre, rise = MathF.Abs( b.z - a.z ) / Metre, high = a.z; if ( rise > flat * 1.3f + 0.8f ) return false;
		// step by step and at the height the map has there: up a flight of stairs and then level is not a straight line
		for ( float far = 0.4f; far < flat; far += 0.4f ) { var at = Vector3.Lerp( a, b, far / flat ).WithZ( high ); if ( nav.GetClosestPoint( at, 1.3f * Metre ) is not { } on || (on - at).WithZ( 0 ).Length > 0.45f * Metre || MathF.Abs( on.z - high ) > 1.1f * Metre ) return false; high = on.z; }
		return MathF.Abs( high - b.z ) < 1.2f * Metre;
	}


	/// <summary>Somewhere near a place where it could stand: by the map, or where it has none, by the floor there.</summary>
	Vector3? Footing( Vector3 at, float near )
	{
		var nav = Scene.NavMesh; if ( nav.IsEnabled ) return nav.GetClosestPoint( at, near );
		return Floor( at.WithZ( WorldPosition.z ) ) is { Hit: true, StartedSolid: false } floor && !Clear( Scene.Trace.Sphere( Girth * Metre, floor.EndPosition + Vector3.Up * 0.95f * Metre, floor.EndPosition + Vector3.Up * 1.5f * Metre ), "npc", "player" ).Run().Hit ? floor.EndPosition : null;
	}

	// ---- a way of its own ----

	// For levels that have no map at all, as somebody else's may. There it feels its way: from where it stands step by step over what would carry it, the steps
	// that bring it nearer first (ours). Where there is a map, what is not on it is not for them.
	const float Span = 0.55f; const int Most = 600;

	/// <summary>One step from a place it can stand on: nothing in the way, and ground that is not too steep.</summary>
	bool Reaches( Vector3 a, Vector3 b, out Vector3 on )
	{
		on = default; var body = new Capsule( Vector3.Up * 0.95f * Metre, Vector3.Up * 1.5f * Metre, Girth * Metre ); var level = b.WithZ( a.z );
		if ( Floor( level ) is not { Hit: true, StartedSolid: false } floor || floor.Normal.z < 0.64f || Past( Scene.Trace.Capsule( body, a, floor.EndPosition ) ).Run().Hit ) return false;
		on = floor.EndPosition; return true;
	}

	/// <summary>Whether it can walk straight there.</summary>
	bool Unbarred( Vector3 a, Vector3 b )
	{
		float flat = (b - a).WithZ( 0 ).Length; int steps = Math.Max( 1, (int)MathF.Ceiling( flat / (Span * Metre) ) ); if ( steps > 80 ) return false; var at = a;
		for ( int i = 1; i <= steps; i++ ) if ( !Reaches( at, Vector3.Lerp( a, b, (float)i / steps ), out at ) ) return false; return MathF.Abs( at.z - b.z ) < 1.1f * Metre;
	}

	/// <summary>Finds a way over the ground that is there, the whole way or none.</summary>
	List<Vector3> Afoot( Vector3 from, Vector3 to )
	{
		if ( (to - from).WithZ( 0 ).Length > 60 * Metre ) return null; if ( Unbarred( from, to ) ) return [to];
		float cell = Span * Metre; var open = new List<((int X, int Y) At, float Cost)>(); var known = new Dictionary<(int X, int Y), (Vector3 Place, (int X, int Y) Before, float Way)> { [(0, 0)] = (from, (0, 0), 0) }; var done = new HashSet<(int X, int Y)>(); float Left1( Vector3 p ) => (to - p).WithZ( 0 ).Length + MathF.Abs( to.z - p.z ) * 0.5f;
		open.Add( ((0, 0), Left1( from )) ); (int X, int Y)? there = null;
		for ( int looked = 0; open.Count > 0 && looked < Most; looked++ )
		{
			int first = 0; for ( int i = 1; i < open.Count; i++ ) if ( open[i].Cost < open[first].Cost ) first = i; var here = open[first].At; open[first] = open[^1]; open.RemoveAt( open.Count - 1 ); if ( !done.Add( here ) ) continue; var (place, _, way) = known[here];
			if ( Left1( place ) < MathF.Max( within, cell ) ) { there = here; break; }
			for ( int x = -1; x <= 1; x++ ) for ( int y = -1; y <= 1; y++ )
			{
				var next = (here.X + x, here.Y + y); if ( x == 0 && y == 0 || known.ContainsKey( next ) ) continue; float goes1 = way + cell * (x != 0 && y != 0 ? 1.414f : 1);       // each place is felt out once: that is what costs
				if ( !Reaches( place, from + new Vector3( next.Item1, next.Item2, 0 ) * cell, out var on ) ) continue; known[next] = (on, here, goes1); open.Add( (next, goes1 + Left1( on ) * 1.4f) );
			}
		}
		if ( there is not { } end ) return null; var steps = new List<Vector3>(); for ( var at = end; at != (0, 0); at = known[at].Before ) steps.Add( known[at].Place ); steps.Reverse(); steps.Add( to );
		// and from each place right to the farthest it can walk to straight
		var found = new List<Vector3>(); var stand = from; for ( int i = 0; i < steps.Count; ) { int far = i; for ( int jump = steps.Count - 1 - i; jump > 0; jump /= 2 ) if ( Unbarred( stand, steps[i + jump] ) ) { far = i + jump; break; } found.Add( stand = steps[far] ); i = far + 1; }
		return found;
	}

	// ---- the steps ----

	/// <summary>Which way it should go now, and whether it goes backwards.</summary>
	Vector3 steers, along; TimeSince brushed = 100; const float Rounds = 340;
	bool Backwards => pace == "Back";

	/// <summary>Finds out where to steer. False once it is there.</summary>
	bool Steer()
	{
		if ( !OnItsWay ) return false; if ( (target.Value - WorldPosition).WithZ( 0 ).Length < MathF.Max( within, 4 ) ) { Halt(); return false; }
		// It begins to turn before a corner, as early as it takes to come round it at this speed.
		float radius = going.Length / (Rounds / Degrees);
		// at a link's near side it goes over (CatalystEnemy.Links); it does not cut that corner
		if ( corner == linkAt && (path[corner] - WorldPosition).WithZ( 0 ).Length < 0.7f * Metre && Cross() ) return false;
		while ( corner < path.Count - 1 && corner != linkAt )
		{
			var at = (path[corner] - WorldPosition).WithZ( 0 ); var on = (path[corner + 1] - path[corner]).WithZ( 0 ).Normal; float bend = at.Length < 1 ? 0 : Vector3.GetAngle( at, on );
			if ( at.Length < Math.Clamp( radius * MathF.Tan( MathF.Min( bend, 120 ) / 2 / Degrees ), 0.25f * Metre, 0.7f * Metre ) || at.Length < 1.2f * Metre && Vector3.Dot( at, on ) < 0 ) corner++; else break;
		}
		var to = (path[corner] - WorldPosition).WithZ( 0 ); bool ends = corner == path.Count - 1; if ( ends && (to.Length < 4 || to.Length < 0.6f * Metre && Vector3.Dot( to, WorldRotation.Forward * (Backwards ? -1 : 1) ) < 0) ) { corner = path.Count; Halt(); return false; }
		// round whoever is in the way
		var dir = to.Normal; foreach ( var who in Others() ) { var off = (WorldPosition - who.WorldPosition); if ( MathF.Abs( off.z ) > 1.5f * Metre ) continue; off = off.WithZ( 0 ); float near = off.Length / Metre; if ( near is > 0.01f and < 1.3f && Vector3.Dot( off, dir ) < 0 && who != enemy ) dir = (dir + (off.Normal + dir.Cross( Vector3.Up ) * 0.6f) * (1.3f - near) * 1.5f).Normal; }
		// along what it has just brushed against
		if ( brushed < 0.25f && Vector3.Dot( along, dir ) > 0 ) dir = (dir + along * 1.5f).Normal;
		steers = dir; return true;
	}
	/// <summary>Which way its face has to look for that.</summary>
	float Course => Rotation.LookAt( Backwards ? -steers : steers ).Yaw();

	/// <summary>One frame of a steady walk or run: where the body faces, as fast as the animation goes. In a bend it goes more slowly, the sharper the bend is.</summary>
	void Strides()
	{
		if ( clipMoves || crossing is not null ) return; if ( pace is null || !OnItsWay ) { going = default; return; }
		var ahead = WorldRotation.Forward.WithZ( 0 ).Normal * (Backwards ? -1 : 1); float off = Vector3.GetAngle( ahead, steers ), dt = MathF.Max( Time.Delta, 0.001f ), bends = off < 20 ? 1 : off.Remap( 20, 100, 1, 0.2f );
		// where the way ends before it is there, it goes right to that end, and does not creep up to it
		float short1 = (path[^1] - target.Value).WithZ( 0 ).Length < within + 0.5f * Metre ? within : 0, left = Left * Metre;
		float speed = MathF.Min( MathF.Min( going.Length + 40 * Metre * dt, pacing * bends ), MathF.Max( MathF.Sqrt( 2 * 14 * Metre * MathF.Max( left - short1, 0 ) ), 1.5f * Metre ) );
		var was = WorldPosition; Treads( ahead * speed * dt ); var got = (WorldPosition - was).WithZ( 0 ); going = got / dt;
		if ( got.Length > speed * dt * 0.3f ) hindered = 0; else if ( hindered > 0.7f ) { hindered = 0; again = 1.5f; asks = 0; reached = 100; Halt(); }       // something is in its way that is on no map: it stands a moment, and does not run on the spot
	}

	/// <summary>
	/// What is in the way of a step: a ball as thick as it is, at its chest. One that starts inside something finds nothing, and so whoever stood pressed
	/// against a thin wall went through it (the user, 2026-12-18): then rays at chest and knee height, as far as its side reaches beyond the step.
	/// </summary>
	SceneTraceResult Ahead( Vector3 by, float girth = Girth )
	{
		var chest = Vector3.Up * 0.9f * Metre; var ran = Clear( Scene.Trace.Sphere( girth * Metre, WorldPosition + chest, WorldPosition + chest + by ) ).Run(); if ( !ran.StartedSolid ) return ran;
		var way = by.WithZ( 0 ).Normal; if ( way.IsNearZeroLength ) return default;
		foreach ( float high in new[] { 0.9f, 0.4f } ) { var from = WorldPosition + Vector3.Up * high * Metre; var r = Clear( Scene.Trace.Ray( from, from + by + way * Round * Metre ) ).Run(); if ( r.Hit && !r.StartedSolid ) return r; }
		return default;
	}

	/// <summary>Takes it a little way over the ground. False if something is in the way or there is no ground there.</summary>
	bool Treads( Vector3 by )
	{
		var ran = Ahead( by );
		if ( ran.Hit ) { var goes1 = by.Normal; by = by.SubtractDirection( ran.Normal.WithZ( 0 ).Normal ).WithZ( 0 ); if ( by.Length > 0.001f ) { along = by.Normal; brushed = 0; } if ( Ahead( by ).Hit ) return false; }
		var next = WorldPosition + by; if ( Floor( next ) is not { Hit: true } floor ) return false; Stand( next, floor ); return true;
	}

	/// <summary>Whether there is room for all of an animation that goes somewhere, until it may be left: nothing in its way, and ground under it.</summary>
	bool Fits( MotionClip clip, float toYaw )
	{
		if ( clip is null ) return false; float from = WorldRotation.Yaw(), whole = clip.Turn[^1] * Degrees, round = Around( toYaw - from ), end = clip.Leaves; if ( MathF.Abs( whole ) > 120 && MathF.Abs( round ) > 90 && MathF.Sign( whole ) != MathF.Sign( round ) ) round += 360 * MathF.Sign( whole );
		var at = WorldPosition; var stands1 = at; const int parts = 12;
		for ( int i = 1; i <= parts; i++ )
		{
			float a = end * (i - 1) / parts, b = end * i / parts, share = MathF.Abs( whole ) > 5 ? clip.TurnAt( b ) * Degrees / whole : (float)i / parts; at += Rotation.FromYaw( from + round * share ) * Step( clip, a, b ) * Metre;
			if ( i % 4 == 0 && (at - stands1).WithZ( 0 ).Length > 4 && !Reaches( stands1, at, out stands1 ) ) return false;
		}
		return true;
	}

	/// <summary>What a clip goes between two moments, in metres, as seen from the body, which may be turning faster or slower than the clip.</summary>
	static Vector3 Step( MotionClip clip, float from, float to ) { var step = clip.WayAt( to ) - clip.WayAt( from ); float turned = -clip.TurnAt( to ), cos = MathF.Cos( turned ), sin = MathF.Sin( turned ); return new( step.Z * cos - step.X * sin, step.X * cos + step.Z * sin, 0 ); }

	/// <summary>Up a step quickly, but not at once: that would be a jerk for every stair.</summary>
	void Stand( Vector3 at, SceneTraceResult floor )
	{
		float way = MathF.Max( 3, (at - WorldPosition).WithZ( 0 ).Length / MathF.Max( Time.Delta, 0.001f ) / Metre * 1.2f ) * Metre * Time.Delta; WorldPosition = at.WithZ( WorldPosition.z + Math.Clamp( floor.EndPosition.z - WorldPosition.z, -way, way ) );
		(ground, groundWas) = (floor.GameObject, floor.GameObject.IsValid() ? floor.GameObject.WorldPosition : default);
	}

	// ---- the ground ----

	/// <summary>Stands on what is there, goes along with it if it moves, and falls if there is nothing. False while it falls.</summary>
	bool Grounded()
	{
		// nothing but itself moves it: whatever takes hold of it has let go again in the next moment
		if ( (hull ??= GetComponent<Rigidbody>()).IsValid() && hull.MotionEnabled ) hull.MotionEnabled = false;
		if ( air ) { Drops(); return false; }
		if ( ground.IsValid() ) { var moved = ground.WorldPosition - groundWas; if ( moved.Length is > 0.001f and < 100 ) WorldPosition += moved; groundWas = ground.WorldPosition; }
		if ( Floor( WorldPosition ) is { Hit: true } floor ) { stood = true; Stand( WorldPosition, floor ); return true; }
		// put down a little too low: it stands on the floor it was meant to (once, when it comes into the world)
		if ( !stood && Clear( Scene.Trace.Ray( WorldPosition + Vector3.Up * 2.2f * Metre, WorldPosition ), "npc", "player" ).Run() is { Hit: true, StartedSolid: false } over ) { stood = true; WorldPosition = over.EndPosition; return true; }
		stood = true; Throw( going ); Drop(); return false;
	}
	bool stood;

	TimeUntil slips;
	/// <summary>Lets it fly, with a speed to begin with.</summary>
	void Throw( Vector3 speed ) { Halt(); air = true; inAir = 0; drop = speed; ground = null; }

	void Drops()
	{
		float dt = Time.Delta; drop += Scene.PhysicsWorld.Gravity * dt; var by = drop * dt; var chest = Vector3.Up * 0.9f * Metre;
		var side = by.WithZ( 0 ); if ( side.Length > 0.01f && Clear( Scene.Trace.Sphere( Girth * Metre, WorldPosition + chest, WorldPosition + chest + side ) ).Run() is { Hit: true, StartedSolid: false } wall ) { var out1 = wall.Normal.WithZ( 0 ).Normal; by = by.SubtractDirection( out1 ); drop = drop.SubtractDirection( out1 ); }
		var down = Down( WorldPosition + by.WithZ( 0 ), 0.4f, -by.z / Metre );
		// nobody stays hanging in the pose they walked with; and whoever has tipped over an edge does not land on that same edge
		if ( !down.Hit || !slips && down.EndPosition.z > fellFrom - 0.6f * Metre ) { WorldPosition += by; Airborne(); return; }
		WorldPosition = down.EndPosition; air = false; (ground, groundWas) = (down.GameObject, down.GameObject.IsValid() ? down.GameObject.WorldPosition : default); drop = going = default;
		// what the landing costs is the landing's (CatalystEnemy.Falls)
		if ( this.IsValid() && Health >= 1 ) Land();
	}
}
