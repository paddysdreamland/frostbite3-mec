using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The s&box layer: s&box's ladders as ladders of Faith's. In s&box, and in every mount of Facepunch's, a ladder is a trigger with the tag "ladder" whose
// thin level side faces the rungs (Sandbox.Movement.MoveModeLadder). In Catalyst it is a line from its foot to the floor she steps off to, with the
// normal to the side she climbs on (CatalystRails.Line). This finds the triggers near her and makes such lines of them; how she gets on, climbs, looks
// about, slides, jumps off and steps over the top is the game's own, told nothing but the line.
// All of it is ours:
// - the side: the one with room to stand on; both have it: hers, but the far one when she stands on the floor at the top;
// - the line: in the plane of what is solid there (the rungs), in the middle, or before her on one wider than 1.28 m (nets, vines, rows of pipes);
// - the foot: the floor by the trigger's lower end, where there is one within a metre of it, else that end (or lower, for a short one high up a shaft);
// - the top: the floor on the far side that her step over the top ends on (LadderClimbExitTopSeq: 0.68 m on from where she climbs, 0.3 m before the line).
//   Where there is none (a hatch with its floor beside the ladder) she climbs until her feet are at the trigger's upper end, and jumps off sideways;
// - a top she cannot stand up on (the ducts Half-Life leads into): the line ends where her hands are at its edge, and going on up she lets go into the
//   game's own ledge moves, which know the low ways in (LadderIntoLow). An edge she reaches from the floor by herself makes no ladder.
// Lower than 1.28 m or leaning more than 30 degrees it is no ladder for her. A mount that knows how its ladders look says where the rungs are
// (one line per mount in LadderLook, in a layer of its own), and her feet and hands go to them: FaithLayer.LadderFeet.cs, .LadderHands.cs.
public sealed partial class CatalystFaithMode
{
	/// <summary>
	/// How a ladder is drawn, as far as it is known: a rung's upper edge in the world, the way up to the next one, and the plane they are in; its side rails
	/// (a point in the middle of each, and half its width).
	/// </summary>
	struct Rungs { public float Step; public Vector3 One; public Vector3? Plane; public (Vector3 At, float Half)[] Rails; public string From; }

	/// <summary>Where the ladder's rungs are: a mount's own layer answers for the ladders it knows (sides `normal`, `across`; `box` round it, world).</summary>
	static partial void GoldSrcRungs( GameObject ladder, BBox box, Vector3 normal, Vector3 up, ref Rungs rungs );
	static Rungs LadderLook( GameObject ladder, BBox box, Vector3 normal, Vector3 up ) { Rungs r = default; GoldSrcRungs( ladder, box, normal, up, ref r ); return r; }

	/// <summary>A ladder trigger as she has it: its line, and what it was made from.</summary>
	sealed class SboxLadder { public GameObject Thing; public Transform Was; public int Side, Across; public CatalystRails.Line Line; public bool Low; public Rungs Rungs; public float Until; public string Note; }

	readonly List<SboxLadder> ladders = new(); SboxLadder onLadder; Grip ladderGrip; string ladderNote = "-";
	readonly List<(GameObject Thing, BBox Box)> ladderNear = new(); float ladderSeen = -1; Vector3 ladderSeenAt;

	partial void LayerLine( Vector3 centre, float radius, bool ladders, bool pipes, CatalystRails.Line skip, ref CatalystRails.Hit? hit )
	{
		if ( !ladders || Controller is null ) return;
		foreach ( var (thing, box) in LaddersNear() )
		{
			if ( !thing.IsValid() || thing == ladderPast || onLadder is not null && skip is not null && ReferenceEquals( onLadder.Line, skip ) && onLadder.Thing == thing ) continue;   // not the one she is on again
			if ( LadderOf( thing, box ) is { Line: { } line } && line.Near( centre, radius ) is { } h && !(hit is { } was && was.Distance <= h.Distance) ) hit = h;
		}
	}

	/// <summary>The ladder triggers within reach of any of her spline queries, once a step: each with all its boxes together, in its own space.</summary>
	List<(GameObject Thing, BBox Box)> LaddersNear()
	{
		var here = WorldPosition; if ( ladderSeen == Time.Now && ladderSeenAt == here ) return ladderNear;
		ladderSeen = Time.Now; ladderSeenAt = here; ladderNear.Clear(); var chest = here + Vector3.Up * 0.9f * Metre;
		foreach ( var tr in Scene.Trace.Sphere( 3.2f * Metre, chest, chest + Vector3.Up * 0.1f ).HitTriggersOnly().WithTag( "ladder" ).RunAll() )
		{
			var thing = tr.Collider?.GameObject; if ( !thing.IsValid() || ladderNear.Any( l => l.Thing == thing ) ) continue;
			BBox? all = null; foreach ( var c in thing.Components.GetAll<Collider>( FindMode.EnabledInSelf ) ) if ( c.IsTrigger ) all = all is { } b ? b.AddBBox( c.LocalBounds ) : c.LocalBounds;
			if ( all is { } box ) ladderNear.Add( (thing, box) );
		}
		return ladderNear;
	}

	/// <summary>The line of a ladder trigger for her where she is now; null: it is none for her. Kept for a second (a hatch over it may open).</summary>
	SboxLadder LadderOf( GameObject thing, BBox local )
	{
		var tx = thing.WorldTransform; var here = WorldPosition; var middle = tx.PointToWorld( local.Center ); var size = local.Size * tx.Scale;
		// its upright axis and, of the other two, the thin one
		var axes = new[] { (Way: tx.Rotation.Forward, Size: MathF.Abs( size.x )), (Way: tx.Rotation.Left, Size: MathF.Abs( size.y )), (Way: tx.Rotation.Up, Size: MathF.Abs( size.z )) };
		int u = Enumerable.Range( 0, 3 ).MaxBy( i => MathF.Abs( axes[i].Way.z ) ); var up = axes[u].Way * MathF.Sign( axes[u].Way.z ); float height = axes[u].Size;
		if ( height < 1.27f * Metre || up.z < 0.866f ) return null;   // 48 units, as Half-Life builds its lowest ones, is 1.28 m
		var level = axes.Where( ( _, i ) => i != u ).OrderBy( a => a.Size ).ToArray(); var thin = level[0].Way; var wide = level[1].Way; float half = level[0].Size / 2, width = level[1].Size;
		// Catalyst's own have a line already; the trigger there is for s&box's own controller (CatalystLevel.SpawnLadder)
		if ( CatalystRails.Nearest( middle, 0, true, true ) is { } own && own.Distance < 0.6f * Metre && own.T is > 0 and < 1 ) return null;

		// from the side she is on; from the floor at its top she goes over the edge, to the far one
		float hers = Vector3.Dot( here - middle, thin ) >= 0 ? 1 : -1; var upper = middle + up * height / 2;
		if ( !airborne && here.z > upper.z - 0.64f * Metre ) hers = -hers;
		float across = 0; if ( width > 1.28f * Metre ) across = Math.Clamp( Vector3.Dot( here - middle, wide ), 0.4f * Metre - width / 2, width / 2 - 0.4f * Metre );
		int step = (int)MathF.Round( across / (0.125f * Metre) ), side = (int)hers;
		var kept = ladders.FirstOrDefault( l => l.Thing == thing && l.Side == side && l.Across == step );
		if ( kept is not null && Time.Now < kept.Until && Time.Now > kept.Until - 1.1f && kept.Was == tx ) return kept;
		if ( kept is not null ) ladders.Remove( kept ); ladders.RemoveAll( l => !l.Thing.IsValid() || Time.Now > l.Until + 5 );
		var made = new SboxLadder { Thing = thing, Was = tx, Side = side, Across = step, Until = Time.Now + 1 }; ladders.Add( made );

		bool a = LadderOpen( middle, thin, up, height, half, out float faceA ), b = LadderOpen( middle, -thin, up, height, half, out float faceB );
		if ( a != b ) hers = a ? 1 : -1;
		var normal = thin * hers; normal = (normal - up * normal.Dot( up )).Normal; float face = hers > 0 ? faceA : faceB;
		made.Rungs = LadderLook( thing, BBox.FromPoints( local.Corners.Select( c => tx.PointToWorld( c ) ) ), normal, up );
		if ( float.IsNaN( face ) ) face = made.Rungs.Plane is { } drawn ? Vector3.Dot( drawn - middle, normal ) : 0; else face += Skin;   // her capsule is as thick as she climbs before the line: not into it
		var on = middle + wide * step * 0.125f * Metre + normal * face; Vector3 At( float z ) => on + up * ((z - on.z) / up.z);   // the line's place at a height

		// its foot: the floor before it
		var lower = middle - up * height / 2; float foot = lower.z; bool stands = false;
		{
			var from = At( lower.z + MathF.Min( height / 2, 1.5f * Metre ) ) + normal * 0.45f * Metre; var tr = LadderRay( from, from.WithZ( lower.z - Metre ) );
			if ( tr.Hit && !tr.StartedSolid ) { foot = tr.HitPosition.z; stands = true; }
		}
		// how far up there is room for her: a slimmer capsule than hers, where she climbs
		float r = 0.24f * Metre, tall = Controller.BodyHeight; var body = new Capsule( Vector3.Up * r, Vector3.Up * (tall - r), r );
		var climb = normal * 0.34f * Metre; var low = At( MathF.Min( foot + 0.1f * Metre, upper.z ) ) + climb; float highest = upper.z + 1.6f * Metre;
		var room = Scene.Trace.Capsule( body, low, At( highest ) + climb ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water", "npc", "player" ).Run();
		if ( room.Hit && !room.StartedSolid ) highest = room.EndPosition.z;
		// its top: the floor her step over it ends on, or a little further (its edge is behind the ladder)
		float? top = null, under = null; string why = "";
		bool Room( Vector3 floor, float high )
		{
			var stand = floor + Vector3.Up * (0.05f * Metre); var her = new Capsule( Vector3.Up * r, Vector3.Up * MathF.Max( r, high - r ), r );
			return new[] { 0.3f, 0.1f, 0.02f }.Any( lift => !Scene.Trace.Capsule( her, stand + Vector3.Up * lift * Metre, stand ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water", "npc", "player" ).Run().StartedSolid );
		}
		foreach ( float past in new[] { 0.38f, 0.5f, 0.65f, 0.8f, 0.25f } )
		{
			foreach ( float over in new[] { 1.2f, 0.4f, 0.05f, -0.4f } )
			{
				var at = At( upper.z + over * Metre ); var from = at - normal * past * Metre;
				if ( at.z > highest + tall || LadderRay( at + normal * 0.1f * Metre, from ).Hit ) continue;   // a wall between
				var tr = LadderRay( from, from.WithZ( MathF.Max( upper.z - 2.6f * Metre, foot + 0.64f * Metre ) ) );
				if ( tr.StartedSolid || !tr.Hit || tr.Normal.z < WalkableUp ) continue;
				if ( !Room( tr.HitPosition, Controller.DuckedHeight ) ) { why = " (no room on it)"; continue; }
				if ( tr.HitPosition.z > highest + 0.1f * Metre || !Room( tr.HitPosition, tall ) ) { why = " (the way up to it is closed)"; under ??= tr.HitPosition.z; continue; }
				top = tr.HitPosition.z; why = $" {past:0.00} m past it"; break;
			}
			if ( top is not null ) break;
		}
		if ( top is { } floor && floor - foot < 1.75f * Metre )   // the step over the top (LadderClimbExitTopSeq) begins 1.65 m below it
		{
			if ( stands ) { made.Note = $"{thing.Name}: its top is {(floor - foot) / Metre:0.00} m up: she needs no ladder"; return made; }
			foot = floor - 1.75f * Metre;   // a short one high up a shaft: her hands are on it, her legs below it
		}
		float end = top ?? MathF.Min( upper.z, highest ) + 1.65f * Metre;   // the climb's driver stops her 1.65 m below the line's end
		if ( top is null && under is { } edge )
		{
			if ( edge - foot < 2.24f * Metre ) { made.Note = $"{thing.Name}: a low way in {(edge - foot) / Metre:0.00} m up: she needs no ladder"; return made; }   // one step of her climb (0.64 m) before her hands are there
			end = MathF.Min( edge + 0.05f * Metre, highest + 1.65f * Metre ); made.Low = true; why = $" ({(edge - upper.z) / Metre:0.00} from its upper end is a low way in)";
		}
		if ( end - foot < 1.28f * Metre ) { made.Note = "too low"; return made; }
		made.Line = new CatalystRails.Line( At( foot ), At( end ), normal, false, true, top is not null );
		made.Note = ladderNote = $"{thing.Name}: open {(a ? "+" : "")}{(b ? "-" : "")} side {hers:0} face {face:0.0} foot {(foot - lower.z) / Metre:0.00} from its lower end, top {(top is { } t ? $"{(t - upper.z) / Metre:0.00} from its upper end" : "no floor")}{why}, rungs {(made.Rungs.Step > 0 ? $"{made.Rungs.Step:0.0} units ({made.Rungs.From})" : "not known")}";
		return made;
	}

	/// <summary>A ladder's side: whether there is room to climb it from there; `face`: what is solid there, from the trigger's middle along `way` (NaN: nothing is).</summary>
	bool LadderOpen( Vector3 middle, Vector3 way, Vector3 up, float height, float half, out float face )
	{
		int open = 0; var faces = new List<float>();
		foreach ( float h in new[] { -0.2f, 0, 0.2f } )
		{
			var m = middle + up * height * h; var outward = LadderRay( m, m + way * (half + 24) );
			if ( !outward.StartedSolid )
			{
				if ( outward.Hit && outward.Distance < half + 20 ) continue;
				open++; var inward = LadderRay( m + way * (half + 1), m - way * (half + 4) ); if ( inward.Hit && !inward.StartedSolid ) faces.Add( half + 1 - inward.Distance );
				continue;
			}
			// the rungs themselves are solid: up to where, seen from outside
			var back = LadderRay( m + way * (half + 24), m ); if ( back.StartedSolid || !back.Hit ) continue;
			float at = half + 24 - back.Distance; if ( at <= half + 2 ) { open++; faces.Add( at ); }
		}
		face = float.NaN; if ( faces.Count > 0 ) { faces.Sort(); face = faces[faces.Count / 2]; }
		return open >= 2;
	}

	SceneTraceResult LadderRay( Vector3 from, Vector3 to ) => Scene.Trace.Ray( from, to ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water", "npc", "player" ).Run();

	/// <summary>
	/// After her step on one of these: where something is in her way that was not when the line was made (a hatch, a lift, somebody), the line does not go on
	/// without her, and a step over the top that gets nowhere is given up. (The game's ladders have nothing in the way.)
	/// </summary>
	void LadderBlocked( float dt )
	{
		if ( onLadder is null || !ReferenceEquals( onLadder.Line, railLine ) || ladderWant is not { } want || rail is Rails.None or Rails.Start ) { ladderStuck = 0; return; }
		// in height only: her step over the top goes forward before she is above the edge, and slides up along it
		float up = Vector3.Dot( want - WorldPosition, railLine.Tangent ); if ( MathF.Abs( up ) < 0.2f * Metre ) { ladderStuck = 0; return; }
		if ( rail != Rails.ExitTop && rail != Rails.ExitBottom ) { railT = Math.Clamp( railT - up / railLine.Length, 0, 1 ); return; }
		ladderStuck += dt; if ( rail != Rails.ExitTop || ladderStuck < 0.15f ) return;
		ladderStuck = 0; railLine = railLine with { ExitAtEnd = false }; onLadder.Line = railLine; ladderNote = onLadder.Note += " - the way over the top is blocked"; velocity = Vector3.Zero; RailIdle();
	}
	Vector3? ladderWant; float ladderStuck;

	/// <summary>
	/// At the end of a line below a low way in, going on up: off the ladder as fast as she climbs (LadderClimbUp: 1.28 m in 0.8 s; IntoHangDatabase has a
	/// row for an edge that high over her feet only while she rises), to the ledge moves (the Fall node's hang and vault entries). That ladder does
	/// not take her again (the hang asks for ladders too) until she stands, or has let go of what she got hold of.
	/// </summary>
	Vector3? LadderIntoLow( Vector3 place, float dt )
	{
		if ( onLadder is not { Low: true } || !ReferenceEquals( onLadder.Line, railLine ) || rail is not (Rails.Idle or Rails.Up) || held.Move.x < 0.5f || HangLook() is > 45 and < 315 ) return null;
		if ( railLine.B.z - 1.65f * Metre - place.z > 0.1f * Metre ) return null;
		ladderPast = onLadder.Thing; ladderNote = onLadder.Note + " - into it"; onLadder = null;
		EndRail(); connectAge = 99;   // in the air nothing of the ladder's places her any more: the grab a step later starts from where she is
		jumpStart = place; jumpStartZ = place.z; hasJumped = false; var way = FallFrom( place, Vector3.Up * 1.6f, dt ); falls = true; railNote = "release"; return way;
	}
	GameObject ladderPast; bool ladderPastHeld;
	void LadderPassed()
	{
		if ( ladderPast is null ) return;
		if ( !airborne || ladderPastHeld && shows == Shows.Air ) { ladderPast = null; ladderPastHeld = false; } else ladderPastHeld |= shows is Shows.Hang or Shows.Vault;
	}

	/// <summary>
	/// On one of these: along with it where it moves, down where it goes away (the game's own lines do neither). `way`: how far it took her. False: on
	/// a line of Catalyst's.
	/// </summary>
	bool LadderCarried( Vector3 place, float dt, out Vector3 way, out Grip on, out Vector3? falls )
	{
		way = default; on = default; falls = null;
		if ( onLadder is null || !ReferenceEquals( onLadder.Line, railLine ) )
		{
			onLadder = ladders.FirstOrDefault( l => l.Line is not null && ReferenceEquals( l.Line, railLine ) ); if ( onLadder is null ) return false;
			ladderGrip = Grip.On( onLadder.Thing, null ); ladderNote = onLadder.Note;
		}
		if ( ladderGrip.Gone ) { gripNote = "off the ladder: it is gone"; onLadder = null; connectAge = 99; falls = LeaveRail( place, place, railYaw, dt, true ); return true; }
		if ( LadderIntoLow( place, dt ) is { } go ) { falls = go; return true; }
		on = ladderGrip; if ( !ladderGrip.Moved( out var s ) ) return true;
		on = ladderGrip; railLine = railLine with { A = s.Place( railLine.A ), B = s.Place( railLine.B ), Normal = s.Way( railLine.Normal ) };
		onLadder.Line = railLine; onLadder.Rungs.One = s.Place( onLadder.Rungs.One ); if ( onLadder.Rungs.Rails is { } rails ) onLadder.Rungs.Rails = Array.ConvertAll( rails, q => (s.Place( q.At ), q.Half) ); onLadder.Was = onLadder.Thing.WorldTransform;
		railJ0 = s.Place( railJ0 ); railExitAt = s.Place( railExitAt ); railYaw += s.Yaw; railYaw0 += s.Yaw; railExitYaw += s.Yaw; railConnectRot0 = Rotation.FromYaw( s.Yaw ) * railConnectRot0;
		way = s.Place( place ) - place; Ride( s, false ); return true;
	}
}
