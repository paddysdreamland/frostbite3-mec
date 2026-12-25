using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The s&box layer: things that move under Faith's hands and feet. Catalyst's city has next to none of them, s&box's maps do.
// What the game has besides its push (CatalystFaith.Pushed.cs; traced 2026-12-24): a platform on her movement feature (+0xfe0). Every update it takes
// the platform's place before and now, works out how far that carries her (+0xf50) and how far it turns her about the upright axis (+0xf60;
// 0x142f3edd0), and every driver that remembers places adds it to them (the vault 0x142ee8d00, the grab 0x142f0daf0, and 0x142f085e0, 0x142f0bae0,
// 0x142f0e7d0, 0x142f10530). What sets the platform was not found.
// Ours, so that she gets along with s&box's moving things: the platform is the thing her probe found the ledge on, or the one she stands on;
// places on it move exactly with it (the game adds one shift to all of them: the same unless the thing turns); when it goes away while she holds
// it she lets go; and what she leaves in the air she leaves with its speed (PaceKept).
public sealed partial class CatalystFaithMode
{
	/// <summary>A thing she holds, and where it was when she last looked.</summary>
	struct Grip
	{
		GameObject thing; Collider shape; Transform was;
		public readonly GameObject Thing => thing;

		public static Grip On( GameObject thing, Collider shape ) => thing.IsValid() ? new() { thing = thing, shape = shape, was = thing.WorldTransform.WithScale( 1 ) } : default;

		/// <summary>It was there and is no more: destroyed, or it or its collider switched off.</summary>
		public readonly bool Gone => thing is not null && (!thing.IsValid() || !thing.Active || shape is not null && (!shape.IsValid() || !shape.Active));

		/// <summary>How it moved since the last look; false when it stands still.</summary>
		public bool Moved( out Shift shift )
		{
			shift = default; if ( !thing.IsValid() ) return false;
			var now = thing.WorldTransform.WithScale( 1 ); if ( now.Position == was.Position && now.Rotation == was.Rotation ) return false;
			var ahead = (now.Rotation * was.Rotation.Inverse).Forward;
			shift = new Shift( was, now, new Vector2( ahead.x, ahead.y ).Length > 0.01f ? YawOf( ahead ) : 0 ); was = now; return true;
		}
	}

	/// <summary>A thing's way from one place to the next, for the places on it; directions and her own turn only about the upright axis, as the game's.</summary>
	readonly record struct Shift( Transform Was, Transform Now, float Yaw )
	{
		public Vector3 Place( Vector3 p ) => Now.PointToWorld( Was.PointToLocal( p ) );
		public Vector3 Way( Vector3 v ) => Rotation.FromYaw( Yaw ) * v;
	}

	Grip hangGrip, climbGrip, vaultGrip, wallGrip, floorGrip;

	partial void LayerHolds( Holding what, GameObject thing, Collider shape )
	{
		var grip = Grip.On( thing, shape );
		switch ( what ) { case Holding.Ledge: hangGrip = grip; break; case Holding.NextLedge: climbGrip = grip; break; case Holding.Obstacle: vaultGrip = grip; break; case Holding.Wall: wallGrip = grip; break; }
	}
	partial void LayerReached() => hangGrip = climbGrip;
	partial void LayerOverLedge() => vaultGrip = hangGrip;

	partial void LayerReset() { easeFull = easeNow = easeWas = Vector3.Zero; placeLeft = null; ladderPast = null; pace = Vector3.Zero; paceGrip = default; paceOn = false; paceWas.Clear(); }
	partial void LayerBeforeMove( float dt, ref Vector3? instead ) => instead = Carried( dt );
	partial void LayerWish( float dt, ref Vector3 wish ) { wish += PaceKept( dt ); ladderWant = rail != Rails.None ? WorldPosition + wish * dt : null; }
	partial void LayerAfterMove() { StandsOn(); LadderBlocked( MathF.Max( Time.Delta, 1e-4f ) ); LadderPassed(); Eased( Time.Delta ); placeLeft = WorldPosition; }
	partial void LayerLands( ref Vector3 flat ) => flat = PaceLands( flat );

	/// <summary>A moving thing against her side is not what she stands on: her floor is looked for past it (a door swung into her made her fall).</summary>
	partial void LayerFloor( Vector3 from, Vector3 way, ref SceneTraceResult floor )
	{
		if ( floor.StartedSolid && floor.GameObject.IsValid() && floor.Body is { BodyType: not PhysicsBodyType.Static } ) floor = Sweep( from, from + way, true ).IgnoreGameObjectHierarchy( MovesWith( floor.GameObject ) ).Run();
	}

	/// <summary>Along with what she holds or stands on, before anything else this step. Not null: it is gone, and she falls.</summary>
	Vector3? Carried( float dt )
	{
		Shift s; var place = WorldPosition; Grip on = default; Vector3 way = Vector3.Zero;   // what carries her, and how far that took her place
		if ( airborne && hang != Hangs.None )
		{
			bool reaches = hang is Hangs.ClimbUp or Hangs.ClimbDown or Hangs.CornerIn or Hangs.CornerOut or Hangs.PastObstacle;
			if ( hangGrip.Gone || reaches && !climbMoved && climbGrip.Gone ) { gripNote = "let go: the ledge is gone"; return Drop( WorldPosition, dt ); }
			if ( reaches && climbGrip.Moved( out s ) ) { climbToL = s.Place( climbToL ); climbToN = s.Way( climbToN ); }
			if ( hangGrip.Moved( out s ) )
			{
				way = s.Place( place ) - place;
				hangL = s.Place( hangL ); hangN = s.Way( hangN ); hangJ0 = s.Place( hangJ0 ); hangRest = s.Place( hangRest ); climbFromL = s.Place( climbFromL ); climbFromN = s.Way( climbFromN );
				hangYaw += s.Yaw; hangYaw0 += s.Yaw; hangYawShown += s.Yaw; cornerYawWas += s.Yaw;
				(hangBehind.Top, hangBehind.Min, hangBehind.Max) = (s.Place( hangBehind.Top ), s.Place( hangBehind.Min ), s.Place( hangBehind.Max )); Ride( s, false );
			}
			on = hangGrip;
		}
		else if ( airborne && vault is not null )
		{
			if ( vaultGrip.Gone ) { gripNote = "vault left: the obstacle is gone"; vault = null; vaultHeave = false; if ( shows == Shows.Vault ) shows = Shows.Air; return FallFrom( WorldPosition, velocity, dt ); }
			if ( vaultGrip.Moved( out s ) ) { way = s.Place( place ) - place; vaultJ0 = s.Place( vaultJ0 ); vaultL = s.Place( vaultL ); vaultE = s.Place( vaultE ); vaultB = s.Place( vaultB ); vaultYaw += s.Yaw; Ride( s, false ); }
			on = vaultGrip;
		}
		else if ( airborne && wall is not null )
		{
			if ( wallGrip.Gone ) { gripNote = "off the wall: it is gone"; LeaveWall(); return FallFrom( WorldPosition, velocity, dt ); }
			if ( wallGrip.Moved( out s ) )
			{
				way = s.Place( place ) - place;
				wall.PlanePoint = G( s.Place( Gs( wall.PlanePoint ) * Metre ) / Metre ); wall.Normal = G( s.Way( Gs( wall.Normal ) ) ); wall.Along = G( s.Way( Gs( wall.Along ) ) ); wallYaw += s.Yaw; Ride( s, true );
			}
			on = wallGrip;
		}
		else if ( airborne && rail != Rails.None && LadderCarried( place, dt, out way, out on, out var falls ) ) { if ( falls is { } f ) return f; }   // FaithLayer.Ladders.cs
		else if ( !airborne ) { if ( floorGrip.Moved( out s ) ) { way = s.Place( place ) - place; Ride( s, true ); } on = floorGrip; }
		else { if ( paceGrip.Moved( out s ) ) way = s.Place( place ) - place; PaceStep( paceGrip, way, dt, false ); return null; }   // in the air: how the thing she left goes on
		PaceStep( on, way, dt, true );
		return null;
	}

	/// <summary>She and her look go along; swept where her capsule collides, so that nothing carries her into a wall.</summary>
	void Ride( Shift s, bool swept )
	{
		var from = WorldPosition; var to = s.Place( from );
		if ( swept && to != from ) { var tr = Sweep( from, to ).Run(); if ( !tr.StartedSolid ) to = tr.EndPosition; }
		WorldPosition = to; if ( lastPlace is { } l ) lastPlace = l + (to - from);
		if ( s.Yaw != 0 && Controller is not null ) { var a = Controller.EyeAngles; a.yaw += s.Yaw; Controller.EyeAngles = a; if ( !float.IsNaN( lastYaw ) ) lastYaw += s.Yaw; seqYaw += s.Yaw; }
		gripNote = $"carried {(to - from).Length / Metre:0.000} m, {s.Yaw:0.0} deg";
	}

	/// <summary>
	/// How fast (m/s) the thing that carries her takes her place along, over its last tenth of a second; in the air, the thing she left. While
	/// <see cref="paceOn"/> her velocity is against it, else against the world.
	/// </summary>
	Vector3 pace; Grip paceGrip; bool paceOn; readonly Queue<(float Dt, Vector3 Way)> paceWas = new();

	void PaceStep( Grip on, Vector3 way, float dt, bool held )
	{
		if ( way.Length > 2 * Metre ) way = Vector3.Zero;   // put somewhere else, not moved there
		bool other = on.Thing != paceGrip.Thing; var before = paceOn ? pace : Vector3.Zero;
		if ( other ) paceWas.Clear();
		paceGrip = on; paceWas.Enqueue( (dt, way) ); while ( paceWas.Count > 1 && paceWas.Sum( p => p.Dt ) - paceWas.Peek().Dt >= 0.1f ) paceWas.Dequeue();
		pace = paceWas.Aggregate( Vector3.Zero, ( a, p ) => a + p.Way ) / paceWas.Sum( p => p.Dt ) / Metre;
		if ( !held ) return;
		// onto something that goes at another speed: hers against the world stays
		if ( (other || !paceOn) && !airborne ) velocity += (before - pace).WithZ( 0 );
		paceOn = true;
	}

	/// <summary>
	/// After a step: an arc that began on what carried her goes on with its speed: along the level in <see cref="Data.FaithArc.Carry"/>, up or down in the take-off.
	/// What the first step is to go further for it.
	/// </summary>
	Vector3 PaceKept( float dt )
	{
		bool flies = airborne && (arc is not null || coilArc is not null) && hang == Hangs.None && vault is null && wall is null && wallMove == WallMoves.None && rail == Rails.None && around is null && bar is null && zip == Zips.None;
		if ( !flies || !paceOn ) return Vector3.Zero;
		paceOn = false; if ( pace.Length < 0.01f || arc is null ) return Vector3.Zero;
		var was = arc.At( arc.Time ); arc.Carry += F( pace.WithZ( 0 ) ); arc.Up += pace.z; if ( arc.Ledge is { } ledge ) ledge.Up += pace.z;
		var more = S( arc.At( arc.Time ) - was ) * Metre; if ( meant is { } m ) meant = m + more;
		gripNote = $"kept {pace.x:0.00} {pace.y:0.00} {pace.z:0.00} m/s"; return more / dt;
	}

	/// <summary>Landing with a velocity against the world: against the thing she left where it is the one she comes down on (another one's speed shows a step later).</summary>
	Vector3 PaceLands( Vector3 flat )
	{
		if ( floorThing.IsValid() && floorThing == paceGrip.Thing ) { paceOn = true; return flat - pace.WithZ( 0 ); }
		paceGrip = default; paceOn = false; pace = Vector3.Zero; paceWas.Clear(); return flat;
	}

	/// <summary>
	/// After a step on the ground: the thing under her for the next one. A loose thing lighter than she is does not carry her (ours): it would
	/// take her along when she kicks it.
	/// </summary>
	void StandsOn()
	{
		if ( airborne || !floorThing.IsValid() ) { floorGrip = default; return; }
		floorGrip = Carries( floorThing ) ? Grip.On( floorThing, floorShape ) : default;
	}
}
