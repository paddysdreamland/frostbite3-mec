using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Over vaults and ledges (the game's path links, CatalystNavigation.Link), and the game's tables for what is played (AI_MAP sections 4 and 10).
// A way that the map alone does not give may go over one link: to its near side, over, and on from its far side. Which clips carry it over is the
// path link table's (CL_LocoPathlinkContextDatabase: vault, step up, jump up, jump down with or without a roll, by height, depth and whether it
// comes running); how high it is carried while they play, and the one link per way, are ours.
public sealed partial class CatalystEnemy
{
	// ---- readied for an attack ----

	/// <summary>
	/// Readied for an attack: the melee manager's flag (0xA4AC845D sets it, 0xCE4DF415 clears it) that the brain's IsCharged asks and that the blows'
	/// tables need as AI.MeleeReady. Every kind has it from the moment it is there (an AITypeEventGate on OnSpawned in aimelee and airanged); the Shock
	/// Protector only while his glove is charged (a CompareBool on the glove's IsCharged).
	/// </summary>
	bool Readied => arms is null || Charge == Charged;

	// ---- the game's tables ----

	/// <summary>
	/// The clip a table picks for it as it is now, with some states given (angles as the game has them: radians, to the right positive). Null if the
	/// table has nothing that fits, or the clip is not one of its own.
	/// </summary>
	MotionClip Picks( string table, params (string Name, float Value)[] given )
	{
		float State( string name )
		{
			foreach ( var (k, v) in given ) if ( k == name ) return v;
			return name switch
			{
				"Ai.Archetype" => Archetype,
				"Weapon.Type" => kind?.WeaponType ?? 0,
				// Ai.Loco.AlertModeEnum: Patrol 0, Run 1, Combat 2
				"CL_Game.AlertMode" or "AI.AlertMode" => fighting || Armed || enemy is not null ? 2 : 0,
				"AI.AlertModeTransitionFrom" => 0,
				"AI.MeleeReady" => Readied ? 1 : 0,
				"AI.DistanceToPlayer" => enemy is null ? 10 : Flat,
				_ => 0,
			};
		}
		return EnemyClips.Pick( table, State ) is { } name ? clips.GetValueOrDefault( name ) ?? clips.FirstOrDefault( c => string.Equals( c.Key, name, StringComparison.OrdinalIgnoreCase ) ).Value : null;
	}

	/// <summary>
	/// Whether it draws the quick way (AI.FastDeploy_Bool; only the Enforcer has such takes, a second instead of three): its group's PlayFastDeploy, which
	/// the game copies over to it (0x143936780). The city's own groups (pf_ambaigroup01 and the rest) have it off; some mission groups have it on.
	/// </summary>
	float FastDeploy => Group?.Rules.FastDeploy == true ? 1 : 0;

	/// <summary>A direction the way the game's tables have it: radians, to the right positive (ours: degrees, to the left positive).</summary>
	static float Ant( float degreesLeft ) => -degreesLeft / Degrees;

	// ---- ways over a link ----

	/// <summary>The link the way it is on goes over, and at which corner it begins: there its near side, at the next one its far side.</summary>
	CatalystNavigation.Link crossLink; int linkAt = -1; bool closedIn;
	// what the last search found, for Plan to take over
	CatalystNavigation.Link routeLink; int routeAt = -1;
	// the last search over links, kept a moment: Reachable asks three times a second
	(Vector3 From, Vector3 To, List<Vector3> Way, CatalystNavigation.Link Link, int At, RealTimeSince When) via = (default, default, null, null, -1, 100);

	/// <summary>A way over one link, where the map alone has none: near the way, the link that takes the least going round; to it, over, on from it.</summary>
	List<Vector3> ViaLink( Vector3 to )
	{
		var city = Scene.GetSystem<CatalystNavigation>(); if ( city is null || city.Links == 0 ) return null;
		if ( via.When < 1 && via.From.Distance( WorldPosition ) < 0.5f * Metre && via.To.Distance( to ) < 0.5f * Metre ) { (routeLink, routeAt) = (via.Link, via.At); return via.Way; }
		List<Vector3> best = null; float cost = float.MaxValue; CatalystNavigation.Link took = null; int at = -1, tried = 0;
		foreach ( var link in city.LinksNear( WorldPosition, to, 40 * Metre ) )
		{
			if ( tried++ >= 4 ) break;
			// which side of it it is on says which way over it goes
			bool onA = Vector3.Dot( WorldPosition - link.From, link.Across ) < 0; if ( onA ? !link.AtoB : !link.BtoA ) continue;
			if ( Ends( link, onA, WorldPosition, city ) is not { } ends ) continue;
			if ( WayOn( WorldPosition, ends.Entry, true ) is not { } there || WayOn( ends.Exit, to, false ) is not { } on ) continue;
			if ( there.Count == 0 ) there.Add( ends.Entry );      // it stands at the near side already
			float length = Length( WorldPosition, there ) + ends.Entry.Distance( ends.Exit ) * 2 + Length( ends.Exit, on );
			if ( length >= cost ) continue;
			cost = length; took = link; best = [.. there, ends.Exit, .. on]; at = there.Count - 1;
		}
		via = (WorldPosition, to, best, took, at, 0); (routeLink, routeAt) = (took, at); return best;
	}

	static float Length( Vector3 from, List<Vector3> corners ) { float sum = 0; var a = from; foreach ( var c in corners ) { sum += a.Distance( c ); a = c; } return sum; }

	/// <summary>
	/// Where it stands before and after a link, near a place along it: the floor of each side, found on the map a little away from the obstacle (the far side
	/// beyond its depth). Null where the map has nothing there: the link belongs to something that is not in the city as it is now.
	/// </summary>
	(Vector3 Entry, Vector3 Exit)? Ends( CatalystNavigation.Link l, bool fromA, Vector3 near, CatalystNavigation city )
	{
		var nav = Scene.NavMesh; float s = l.Length < 0.6f * Metre ? l.Length * 0.5f : Math.Clamp( Vector3.Dot( near - l.From, l.Along ), l.Length * 0.15f, l.Length * 0.85f );
		var q = l.From + l.Along * s;
		Vector3? Snap( Vector3 edge, Vector3 outward, float floor, float[] far )
		{
			foreach ( float d in far )
			{
				var c = (edge + outward * d * Metre).WithZ( floor );
				if ( nav.GetClosestPoint( c, 0.9f * Metre ) is { } p && (p - c).WithZ( 0 ).Length < 0.7f * Metre && MathF.Abs( p.z - floor ) < 1.2f * Metre ) return p;
			}
			return null;
		}
		// the near side a little way off, for a straight run at it; the far side close beyond
		float[] runUp = [2.5f, 1.5f, 1.0f, 0.6f], beyond = [0.8f, 1.2f, 1.6f];
		var a = Snap( q, -l.Across, l.FloorA, fromA ? runUp : beyond ); var b = Snap( q + l.Across * l.Depth, l.Across, l.FloorB, fromA ? beyond : runUp );
		if ( a is null || b is null ) { if ( city.Knows( q ) ) l.Failed = 0; return null; }
		return fromA ? (a.Value, b.Value) : (b.Value, a.Value);
	}

	// ---- going over ----

	sealed class Crossing
	{
		public Vector3 From, Dir; public float Yaw, YawWas, Rise, Edge, Depth, FloorA, FloorB; public int Type;
		public readonly List<MotionClip> Clips = new(); public int Index; public float At;
		/// <summary>The first clip: where it came in, when it reaches the edge, and how much its run-up is stretched to get there.</summary>
		public float Start, Contact, Stretch = 1;
		/// <summary>How far it had come when the clip now playing began.</summary>
		public float Before, Gone;
		/// <summary>Where each clip is left (a take-off where its root begins to drop: there the game branches into the fall, JumpDownToFalling).</summary>
		public float[] Ends;
		/// <summary>How high the clips take it in all, how much that is scaled to the link's own height, and how long all of it is; how much of each had gone before.</summary>
		public float LiftEnd, Scale = 1, Total, LiftBefore, TimeBefore; public bool Lifts;
	}
	Crossing crossing;

	/// <summary>
	/// It is at a link's near side: what carries it over, by the path link table, and off it goes, straight across. The clips have their run-up in them,
	/// and the game comes into them in phase (BranchInPhase): so here the first comes in where as much run-up is left as there is way to the edge.
	/// False if it has nothing for that link.
	/// </summary>
	bool Cross()
	{
		if ( crossLink is not { } link || linkAt < 0 || linkAt + 1 >= path.Count ) return false;
		bool fromA = Vector3.Dot( WorldPosition - link.From, link.Across ) < 0; var dir = link.Across * (fromA ? 1 : -1);
		float edge = MathF.Max( fromA ? -Vector3.Dot( WorldPosition - link.From, link.Across ) : Vector3.Dot( WorldPosition - link.From, link.Across ) - link.Depth, 0 ) / Metre;
		var to = path[linkAt + 1]; float rise = (to.z - WorldPosition.z) / Metre;
		// a vault is a vault; a ledge is a jump down or a climb up by which way it goes (the server's PathLinkRuntimeType)
		int type = link.Data.Kind == PathLink.Kinds.Vault ? 2 : rise < -0.3f ? 0 : 4; bool moving = going.Length > 1.2f * Metre;
		var first = Picks( EnemyClips.Links, ("CL_Game.PathLink.Type", type), ("CL_Game.PathLink.Move.Angle", 0), ("CL_Game.HeightOffset", rise), ("CL_Game.PathLink.IsMoving", moving ? 1 : 0), ("CL_Game.PathLink.Depth", link.Depth / Metre) );
		if ( first is null ) { link.Failed = 0; return false; }
		var c = new Crossing { From = WorldPosition, Dir = dir, Yaw = Rotation.LookAt( dir ).Yaw(), YawWas = WorldRotation.Yaw(), Rise = rise, Type = type, Edge = edge, Depth = link.Depth / Metre, FloorA = WorldPosition.z, FloorB = to.z };
		c.Clips.Add( first );
		if ( type == 4 && first.Name.Contains( "JumpUp" ) && Named( $"Traversal_{family}_JumpUp_{(rise < 2.8f ? "2_64m" : "3m")}" ) is { } climb ) c.Clips.Add( climb );
		if ( type == 0 )
		{
			// the fall the game blends by height: of its takes the nearest; then the landing the landing table has for that height
			bool roll = !first.Name.Contains( "NoRoll", StringComparison.OrdinalIgnoreCase ); float deep = -rise;
			var falls = (roll ? new[] { 2f, 4, 7 } : new[] { 1f, 2 }).OrderBy( h => MathF.Abs( h - deep ) ).Select( h => Named( $"Traversal_{family}_JumpDown{(roll ? "" : "NoRoll")}_{h}m" ) ).FirstOrDefault( x => x is not null );
			if ( falls is not null ) c.Clips.Add( falls );
			if ( Picks( EnemyClips.LinkLandings, ("CL_Game.HeightOffset", rise) ) is { } lands ) c.Clips.Add( lands );
		}
		// where each is left: a take-off of a jump down where its root begins to drop (the game goes into the fall there), the others as they leave
		c.Ends = c.Clips.Select( Lasts ).ToArray(); bool takesOff = first.Name.Contains( "Takeoff", StringComparison.OrdinalIgnoreCase );
		if ( type == 0 && first.Lift is not null && c.Clips.Count > 1 ) for ( float t = 0; t < c.Ends[0]; t += 1 / 60f ) if ( first.LiftAt( t ) < -0.05f ) { c.Ends[0] = t; break; }
		// Where the first reaches the edge: its Connect bone - what the game's AlignToVaultDriver pins to CL_Game.PathLink.FocalPoint along ConnectNormal -
		// stands on the edge, so many metres ahead of it at the clip's start (a vault 1x1 4.97 m, a step up 1.39 m, a take-off 0.63 m), and stays there until
		// the body has come that far. A clip without one: ours, a take-off where it is left, a vault at the top of its rise, a step half way up.
		float lasts = c.Ends[0], touch;
		if ( first.AnchorAt( 0 ) is { } edgeAt && edgeAt.M43 > 0.05f ) { touch = lasts; for ( float t = 0; t < lasts; t += 1 / 60f ) if ( first.WayAt( t ).Z >= edgeAt.M43 ) { touch = t; break; } }
		else { touch = takesOff ? lasts : Touches( first, lasts ); if ( !takesOff && (touch < lasts * 0.2f || touch > lasts * 0.9f) ) touch = lasts * 0.55f; }
		float reach = first.WayAt( touch ).Z; c.Contact = touch;
		// a run-up shorter than the way to the edge (the jump down without a roll drops a metre on): it runs on to where the clip would begin, and begins there
		if ( edge > reach * 1.3f + 0.3f && !closedIn ) { closedIn = true; path.Insert( linkAt + 1, (WorldPosition + dir * (edge - reach) * Metre).WithZ( WorldPosition.z ) ); linkAt++; return false; }
		closedIn = false;
		if ( reach > edge + 0.05f ) { float want = reach - edge; for ( float t = 0; t < touch; t += 1 / 60f ) if ( first.WayAt( t ).Z >= want ) { c.Start = t; break; } }
		else c.Stretch = reach > 0.1f ? Math.Clamp( edge / reach, 1, 1.8f ) : 1;
		// how high the clips take it, scaled so that all of it ends on the far side's floor
		c.Lifts = c.Clips.Any( k => k.Lift is not null );
		for ( int i = 0; i < c.Clips.Count; i++ ) { float from = i == 0 ? c.Start : 0; c.LiftEnd += c.Clips[i].LiftAt( c.Ends[i] ) - c.Clips[i].LiftAt( from ); c.Total += MathF.Max( c.Ends[i] - from, 0.01f ); }
		if ( MathF.Abs( c.LiftEnd ) > 0.3f ) c.Scale = Math.Clamp( rise / c.LiftEnd, 0.4f, 2.5f );
		c.At = c.Start; walking = false; going = default; crossing = c; Play( first, true, 1, c.Start ); return true;
	}

	MotionClip Named( string name ) => clips.GetValueOrDefault( name ) ?? clips.FirstOrDefault( k => string.Equals( k.Key, name, StringComparison.OrdinalIgnoreCase ) ).Value;
	static float Lasts( MotionClip k ) => MathF.Min( k.Leaves + Blend, k.Duration );

	/// <summary>When a clip is at the obstacle: at the top of a rise that comes down again (a vault), half way up one that stays up (a step), else where the hips are highest.</summary>
	float Touches( MotionClip k, float lasts )
	{
		if ( k.Lift is null ) return Highest( k ); float top = 0, at = 0; for ( float t = 0; t < lasts; t += 1 / 60f ) { float l = k.LiftAt( t ); if ( l > top ) (top, at) = (l, t); }
		if ( top < 0.2f ) return Highest( k ); if ( k.LiftAt( lasts ) < top * 0.5f ) return at;
		for ( float t = 0; t < lasts; t += 1 / 60f ) if ( k.LiftAt( t ) > top * 0.5f ) return t; return at;
	}

	/// <summary>When in a clip its hips are highest: over the obstacle.</summary>
	float Highest( MotionClip k )
	{
		hips ??= mount is null ? -1 : Array.IndexOf( EnemyClips.SkeletonOf( mount ).Bones, "Hips" ); if ( hips < 0 ) return Lasts( k ) * 0.55f;
		int best = 0, last = (int)(Lasts( k ) * k.FrameRate); for ( int i = 0; i < Math.Min( last, k.Frames.Length ); i++ ) if ( k.Frames[i][hips.Value].M42 > k.Frames[best][hips.Value].M42 ) best = i;
		return best / k.FrameRate;
	}
	static int? hips;

	/// <summary>One frame of going over: straight across as the clips go (natural speed; only a run-up too short for the way is stretched), at the height the kind of link takes it to.</summary>
	void Crosses()
	{
		var c = crossing; c.At += Time.Delta; var clip = c.Clips[c.Index];
		if ( c.At >= c.Ends[c.Index] )
		{
			c.LiftBefore += clip.LiftAt( c.Ends[c.Index] ) - clip.LiftAt( c.Index == 0 ? c.Start : 0 ); c.TimeBefore += c.Ends[c.Index] - (c.Index == 0 ? c.Start : 0);
			c.Before = c.Gone; c.Index++; c.At = 0;
			if ( c.Index >= c.Clips.Count ) { Over( c ); return; }
			clip = c.Clips[c.Index]; Play( clip, true );
		}
		float t = c.At;
		if ( c.Index == 0 ) { float w0 = clip.WayAt( c.Start ).Z, wc = clip.WayAt( c.Contact ).Z, w = clip.WayAt( t ).Z; c.Gone = t <= c.Contact ? (w - w0) * c.Stretch : (wc - w0) * c.Stretch + (w - wc); }
		else c.Gone = c.Before + clip.WayAt( t ).Z;
		float Smooth( float x ) { x = Math.Clamp( x, 0, 1 ); return x * x * (3 - 2 * x); }
		float share = c.Type switch
		{
			// over the obstacle and down on its far side
			2 => Smooth( (c.Gone - c.Edge - c.Depth) / 0.4f ),
			// a step: up around when it reaches the edge; a jump up: in the climb
			4 => c.Clips.Count == 1 ? Smooth( (t - c.Contact + 0.3f) / 0.45f ) : c.Index == 0 ? 0 : Smooth( t / (c.Ends[c.Index] * 0.75f) ),
			// down: on the edge for the take-off, falling through the fall, on the floor for the landing
			_ => c.Index == 0 ? 0 : c.Index == 1 && c.Clips.Count == 3 ? MathF.Pow( Math.Clamp( t / c.Ends[c.Index], 0, 1 ), 2 ) : Smooth( t / 0.3f ),
		};
		float z = c.FloorA + (c.FloorB - c.FloorA) * share;
		if ( c.Lifts )
		{
			// the clips' own rise and fall, scaled to the link; what is left of the difference between the floors spread over the whole
			float lifted = c.LiftBefore + clip.LiftAt( t ) - clip.LiftAt( c.Index == 0 ? c.Start : 0 ), whole = Math.Clamp( (c.TimeBefore + t - (c.Index == 0 ? c.Start : 0)) / c.Total, 0, 1 );
			z = c.FloorA + lifted * c.Scale * Metre + (c.FloorB - c.FloorA - c.LiftEnd * c.Scale * Metre) * Smooth( whole );
		}
		WorldPosition = (c.From + c.Dir * c.Gone * Metre).WithZ( z );
		Face( c.YawWas + Around( c.Yaw - c.YawWas ) * MathF.Min( (c.Index == 0 ? c.At - c.Start : 1) / 0.2f, 1 ) );
	}

	/// <summary>Over: on the floor where it has come to, and on its way again from there.</summary>
	void Over( Crossing c )
	{
		crossing = null; Face( c.Yaw ); groundWas = default; ground = null; linkAt = -1; crossLink = null;
		if ( Floor( WorldPosition ) is { Hit: true } floor ) Stand( WorldPosition, floor );
		walking = pace is not null; if ( target is not null ) Plan();
	}
}
