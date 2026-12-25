using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith's obstacle analysis and her wall moves: the wall-run (left and right), the wall-climb and the jump off a wall-run, from the game's
// code and data (traced 2026-12-20 from the user's dump; the facts, with the functions they come from, are in
// C:\FrostbitePort\reference\faith_map\FAITH_MAP.md section 2f). Our own code after those rules; what is not yet the game's is said where
// it is and listed in GAPS.md.
public sealed partial class CatalystFaithMode
{
	/// <summary>An obstacle analysis result (MovementSystem.Obstacle.*): type, where the face was hit, its normal, height over her feet and horizontal distance (metres).</summary>
	struct Obstacle
	{
		public int Type; public Vector3 Position, Normal; public float Height, Distance, GapLo, GapHi; public bool Spline;
		/// <summary>The thing that was hit, what it forbids her (<see cref="TraversalFlags"/>) and whether it is barbed wire there.</summary>
		public GameObject Thing; public Collider Shape; public int Cant; public bool Barbed;
	}
	float lastTraceYaw;
	// MovementSystem.Obstacle.Type: 0 None, 1 Wall, 2 Ledge, 3 WallRight, 4 WallLeft (5 Floor, 6 VaultLedge, 7 AssistLedge, 8/9 corner ledges, 10 springboard)
	const int ObstacleNone = 0, ObstacleWall = 1, ObstacleLedge = 2, ObstacleWallRight = 3, ObstacleWallLeft = 4;

	Obstacle obstacle, wallObstacle;       // MovementSystem.Obstacle.*; Wallrun.Obstacle.* (the Jump and Fall nodes' CopyObstacle(Wallrun) tags)
	Vector3 previousWallNormal;            // Wallrun.PreviousObstacle.Normal (the Wallrun node copies Wallrun.Obstacle.Normal to it on entry)
	int runsAny, runsWall, runsClimb;      // MovementSystem.ConsecutiveWallruns.AnyType / WallRun / WallClimb (Query.ResetMoves in locomotion)
	bool hasJumped;                        // Wallrun.HasJumped: set by the Jump node, cleared by the Wallrun node
	Vector3 jumpStart;                     // Character.JumpStartPosition
	FaithWallrun wall; FaithSequence wallSeq; float wallTick, wallYaw; bool climbs;
	bool wallLow;                          // the WallrunLow node (WallrunDriverLow), not the Wallrun node
	float wallTimestamp = -10;             // Wallrun.Timestamp (TimestampTag SetOnUpdate in the Wallrun and WallrunLow nodes)
	string wallNote = "-";

	/// <summary>The probe's band heights over her feet after the bottom one (0x142edc730: 1.4, 1.48, 1.76, 1.84, 2.12, 2.2 m).</summary>
	static readonly float[] Heights = { 1.4f, 1.48f, 1.76f, 1.84f, 2.12f, 2.2f };

	/// <summary>
	/// The forward probe of the obstacle analysis (0x142f12e10 and what it calls): along her look, turned toward the stick by up to 25 deg
	/// when she moves faster than 1 m/s and pushes the stick more than half (StrafeAdjust 25, lerp 10..45, ignored past 90); two columns
	/// 0.12 m either side of her middle, each six 0.24 m boxes stacked between the heights, swept 2.5 m ahead.
	/// </summary>
	Obstacle Analyze( Vector3 feet, float lookYaw, Vector3 velocity, float magnitude, float stickAngle )
	{
		float adjust = 0;
		if ( new Vector2( velocity.x, velocity.y ).Length > 1 && magnitude > 0.5f )
		{
			float a = (stickAngle - MathF.PI / 2) * 180 / MathF.PI; // the stick off ahead: left positive (the drivers' angle: 0 right, pi/2 ahead)
			if ( MathF.Abs( a ) < 90 ) adjust = Math.Clamp( (MathF.Abs( a ) - 10) / (45 - 10), 0, 1 ) * 25 * MathF.Sign( a );
		}
		var rot = Rotation.FromYaw( lookYaw + adjust ); lastTraceYaw = lookYaw + adjust;
		// the bottom band starts 0.32 m over the floor below her (Floor.Position), kept within -0.32 .. 1.32 m of her feet
		var down = Scene.Trace.Ray( feet + Vector3.Up * 0.1f * Metre, feet + Vector3.Down * 20 * Metre ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		float floorZ = down.Hit ? down.HitPosition.z : feet.z - 20 * Metre;
		var h = new float[Heights.Length + 1]; h[0] = Math.Clamp( 0.32f + (floorZ - feet.z) / Metre, -0.32f, 1.32f ); Heights.CopyTo( h, 1 );
		var a1 = Column( feet + rot.Left * 0.12f * Metre, rot, h, feet );
		var b1 = Column( feet - rot.Left * 0.12f * Metre, rot, h, feet );
		// which column's answer (0x142f12e10 after the ledge refine, read 2026-12-20 night): both columns ledges that pair up (0x142f4b540; read
		// here as normals within 0.92 - its plane test of 0.08 m not ported) are stored by 0x142f449c0: the point where their edges meet, or
		// for parallel edges their midpoint, the normal their average; each hand keeps its own column's point and normal (FoundLedge's per-hand
		// fields). A ledge in only one column, or two that do not pair, stores NOTHING (Faith's analyzer has no second pass, +0x9d): no ledge.
		// Both walls on one face: the store at 0x142f137c9, the midpoint and A's normal. Not ported: the edges' meeting point (corner ledges);
		// two different walls: the nearer (INFERRED, GAPS.md).
		Obstacle pick;
		if ( a1.Type == ObstacleLedge && b1.Type == ObstacleLedge && Vector3.Dot( a1.Normal, b1.Normal ) > 0.92f )
		{
			pick = b1; pick.Position = (a1.Position + b1.Position) * 0.5f; pick.Normal = (a1.Normal + b1.Normal).Normal; pick = Measured( pick, feet );
		}
		else if ( a1.Type == ObstacleLedge || b1.Type == ObstacleLedge ) pick = new Obstacle { Type = ObstacleNone };
		else if ( a1.Type > 0 || b1.Type > 0 ) pick = a1.Type <= 0 ? b1 : b1.Type <= 0 ? a1 : a1.Distance <= b1.Distance ? a1 : b1;
		else pick = a1.Type == ObstacleNone ? a1 : b1;
		// a wall (every band hit), or one that rises past 1.5 m without a ledge: head on within 35 deg, else to her right or left. The
		// analyzer's side vector (+0x40) is the game's +x of her trajectory, her LEFT (the game's frame maps to s&box by the rotation
		// (x, y, z) -> (z, x, y), CatalystLevel.ToTransform): a face turned to her left is a wall on her right (WallrunRightSeq's feet are on
		// her right: test course 2026-12-20)
		if ( pick.Type == ObstacleWall || (pick.Type == ObstacleNone && pick.Height > 1.5f) )
			pick.Type = MathF.Abs( Vector3.Dot( pick.Normal, rot.Forward ) ) >= 0.8191f ? ObstacleWall : Vector3.Dot( rot.Left, pick.Normal ) > 0 ? ObstacleWallRight : ObstacleWallLeft;
		// FindJumpLedge (0x142f14460): nothing hit at all -> the jump ledge (0x142f12b00)
		if ( pick.Type < 0 && JumpLedge( feet, rot ) is { } jl ) pick = jl;
		if ( pick.Type < 0 ) pick.Type = ObstacleNone;
		// FindFreeClimbSplines (0x142f02740): a free-climb line within 0.3 m of a point 1.2 m up and 0.3 m ahead replaces the result
		if ( SplineLedge( feet + Vector3.Up * 1.2f * Metre + rot.Forward * 0.3f * Metre, 0.3f, feet, feet ) is { } sl ) pick = Measured( sl, feet );
		return pick;
	}

	/// <summary>
	/// One column, bottom band up (0x142f450c0): a band hits the wall when what it hits is within 20 deg of upright and faces her; hits go on
	/// being the same face while within 0.08 m of its plane with normals within 0.92. A free band over the wall is a ledge; every band hit is
	/// a wall; nothing hit is nothing.
	/// </summary>
	Obstacle Column( Vector3 origin, Rotation rot, float[] h, Vector3 feet, float reach = 2.5f )
	{
		var ahead = rot.Forward; int hits = 0, examined = 0; var last = new Obstacle(); bool any = false;
		for ( int i = 1; i < h.Length; i++ )
		{
			float lo = h[i - 1], hi = h[i]; if ( hi <= lo ) continue; examined++;
			float half = (hi - lo) * 0.5f; var c = origin + Vector3.Up * (lo + half) * Metre;
			var box = new BBox( new Vector3( -0.12f, -0.12f, -half ) * Metre, new Vector3( 0.12f, 0.12f, half ) * Metre );
			var tr = Scene.Trace.Box( box, c, c + ahead * reach * Metre ).Rotated( rot ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
			if ( tr.Hit && !tr.StartedSolid && MathF.Abs( tr.Normal.z ) < 0.342f && Vector3.Dot( ahead, tr.Normal ) < 0 && TraversalFlags.Of( tr ) is var cant && (cant & TraversalFlags.NoObstacle) != TraversalFlags.NoObstacle )
			{
				// the previous hit against the new face's plane (0x142f450c0): within 0.08 m with normals within 0.92, the same face; the new face in
				// front of the previous one (the previous behind its plane) with every normal component within 0.707, the wall starts again from it;
				// a face set back (or turned away) ends the wall: the previous face's top is a ledge
				float behindNew = any ? Vector3.Dot( tr.Normal, last.Position - tr.HitPosition ) / Metre : 0;
				bool same = !any || (MathF.Abs( behindNew ) < 0.08f && Vector3.Dot( tr.Normal, last.Normal ) > 0.92f);
				bool similar = MathF.Abs( tr.Normal.x - last.Normal.x ) <= 0.707f && MathF.Abs( tr.Normal.y - last.Normal.y ) <= 0.707f && MathF.Abs( tr.Normal.z - last.Normal.z ) <= 0.707f;
				if ( !same && !(behindNew < 0 && similar) ) { last.Type = ObstacleLedge; last.GapLo = h[Math.Max( 0, i - 2 )]; last.GapHi = hi; return Measured( last, feet ); }
				hits = same ? hits + 1 : 1;
				last.Position = tr.HitPosition; last.Normal = tr.Normal; any = true;
				last.Thing = tr.GameObject; last.Shape = tr.Collider; last.Cant = cant; last.Barbed = TraversalFlags.Barbed( tr );
				continue;
			}
			if ( hits > 0 ) { last.Type = ObstacleLedge; last.GapLo = h[Math.Max( 0, i - 2 )]; last.GapHi = hi; return Measured( last, feet ); }
		}
		last.Type = !any ? -1 : hits == examined ? ObstacleWall : ObstacleNone;
		return Measured( last, feet );
	}

	/// <summary>MovementSystem.Obstacle.Type 7: the edge a jump is helped from (MovementSystem.HasJumpLedge).</summary>
	const int ObstacleAssistLedge = 7;

	/// <summary>
	/// The jump ledge (0x142f12b00, read 2026-12-20): P = the trace origin + TraceDistance (2.5 m) along the trace. A 0.3 m ball cast
	/// down 8.3 m from 0.3 m over P; floor within 1.28 m of its start -> none. Else the forward probe again, turned round: from P + 0.16 m
	/// up back toward her (forward and side reversed) over 4 m (2.5 + 1.5), with the bands -0.64, 0, 0.32, 0.64; a ledge it finds is an
	/// AssistLedge - the edge she just ran off, or the one ahead that she jumps before. Its place: the ledge's top (the mount's LedgeTop,
	/// as for every ledge). Not ported: FindHangPosition run on it (0x142f25b50 / 0x142f129c0). The bands are taken from the reversed
	/// origin as the mount's columns take them (the game's +0x70 feet vs +0x30 origin: not separated, GAPS.md).
	/// </summary>
	Obstacle? JumpLedge( Vector3 feet, Rotation rot )
	{
		var p = feet + rot.Forward * 2.5f * Metre;
		var from = p + Vector3.Up * 0.3f * Metre;
		var down = Scene.Trace.Sphere( 0.3f * Metre, from, from + Vector3.Down * 8.3f * Metre ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		if ( down.StartedSolid || (down.Hit && down.Distance / Metre < 1.28f) ) return null;
		var back = Rotation.FromYaw( rot.Yaw() + 180 ); var o = p + Vector3.Up * 0.16f * Metre;
		float[] h = { -0.64f, 0, 0.32f, 0.64f };
		var a1 = Column( o + back.Left * 0.12f * Metre, back, h, feet, 4 );
		var b1 = Column( o - back.Left * 0.12f * Metre, back, h, feet, 4 );
		if ( a1.Type != ObstacleLedge || b1.Type != ObstacleLedge || Vector3.Dot( a1.Normal, b1.Normal ) <= 0.92f ) return null;
		var pick = b1; pick.Position = (a1.Position + b1.Position) * 0.5f; pick.Normal = (a1.Normal + b1.Normal).Normal;
		// the bands' heights are over the reversed origin: the gap in feet terms for the top probe
		float lift = (o.z - feet.z) / Metre; pick.GapLo += lift; pick.GapHi += lift;
		if ( !LedgeTop( ref pick, feet, pick.GapLo, pick.GapHi, out _, out _ ) ) return null;
		pick.Type = ObstacleAssistLedge; return Measured( pick, feet );
	}

	static Obstacle Measured( Obstacle o, Vector3 feet )
	{
		o.Height = (o.Position.z - feet.z) / Metre; o.Distance = new Vector2( o.Position.x - feet.x, o.Position.y - feet.y ).Length / Metre; return o;
	}

	static float YawBetween( Vector3 a, Vector3 b ) => MathF.Abs( Wrap( MathF.Atan2( b.y, b.x ) * 180 / MathF.PI - MathF.Atan2( a.y, a.x ) * 180 / MathF.PI ) );

	/// <summary>MovementSystem.CanWallrunOnSurface, from the obstacle analysis.</summary>
	bool canWallrun = true;

	/// <summary>MovementSystem.IsWallrunAllowed (kernel a0350800), Unlock.ExtendedWallrun taken as unlocked (3 any / 2 wall-runs).</summary>
	bool WallrunAllowed( float fallingSpeed )
	{
		var o = obstacle;
		bool newWall = runsAny == 0 || YawBetween( previousWallNormal, o.Normal ) > 45;
		bool side = o.Type is ObstacleWallLeft or ObstacleWallRight;
		var flatN = o.Normal.WithZ( 0 ); flatN = flatN.Length > 1e-5f ? flatN.Normal : flatN;
		bool inFront = Vector3.Dot( flatN, (jumpStart - o.Position) / Metre ) > 0.3f;
		float startDistance = new Vector2( jumpStart.x - o.Position.x, jumpStart.y - o.Position.y ).Length / Metre;
		bool near = hasJumped && startDistance < (fallingSpeed > -0.1f ? 8 : 4);
		return newWall && fallingSpeed > -3 && canWallrun && runsAny < 3 && runsWall < 2 && side && inFront && near;
	}

	/// <summary>
	/// MovementSystem.IsLowWallrunAllowed (kernel a0350800): IsWallrunAllowed without its last clause (HasJumped and the jump start within 8 / 4
	/// m): a new wall, falling slower than 3 m/s, the counts under their limits (Unlock.ExtendedWallrun taken as unlocked), a wall to her side,
	/// the jump started more than 0.3 m out from its face.
	/// </summary>
	bool LowWallrunAllowed( float fallingSpeed )
	{
		var o = obstacle;
		bool newWall = runsAny == 0 || YawBetween( previousWallNormal, o.Normal ) > 45;
		var flatN = o.Normal.WithZ( 0 ); flatN = flatN.Length > 1e-5f ? flatN.Normal : flatN;
		bool inFront = Vector3.Dot( flatN, (jumpStart - o.Position) / Metre ) > 0.3f;
		return newWall && fallingSpeed > -3 && canWallrun && runsAny < 3 && runsWall < 2 && o.Type is ObstacleWallLeft or ObstacleWallRight && inFront;
	}

	/// <summary>The Fall node's LowWallrun window: the fall clip's (JumpFallSeq, CrouchFallSeq and SlideFallSeq all 0..40).</summary>
	bool LowWallrunOpen() => falls && airSeq is null && (fallSeq ?? FaithPoses.Sequence( "JumpFallSeq" )) is { } q && q.Open( "LowWallrun", airTick );

	/// <summary>Wallrun.LateJumpAllowed (kernel a0350800): under 0.15 s since Wallrun.Timestamp, which the wall-run nodes set every update.</summary>
	bool LateWallJumpAllowed => Time.Now - wallTimestamp < 0.15f;

	/// <summary>MovementSystem.IsWallClimbAllowed (kernel a0350800), Unlock.ExtendedWallrun taken as unlocked (2 climbs / 3 any).</summary>
	bool WallClimbAllowed( float fallingSpeed, Vector3 here )
	{
		var o = obstacle;
		bool counts = runsClimb < 2 && runsAny < 3;
		bool close = fallingSpeed > -5 && new Vector2( o.Position.x - here.x, o.Position.y - here.y ).Length / Metre < 0.8f;
		bool newWall = runsAny == 0 || YawBetween( previousWallNormal, o.Normal ) > 45;
		return counts && o.Type == ObstacleWall && close && canWallrun && newWall;
	}

	/// <summary>
	/// While she jumps or falls: the analysis, its copy into Wallrun.Obstacle, and the Jump / Fall nodes' ways onto a wall: WallClimb
	/// (IsWallClimbAllowed, not falling, Ctrl not held) before Wallrun (IsWallrunAllowed, Character.IsMoving), the Jump node inside its
	/// sequence's JumpBranch window, the Fall node after its first update.
	/// </summary>
	Vector3? IntoWall( Vector3 here, Vector3 airVelocity, float magnitude, float stickAngle, float dt )
	{
		wallObstacle = obstacle; // the analysis ran just before (AnalyzeForVault)
		bool window = airSeq is not null ? airSeq.Open( "JumpBranch", airTick ) : falls && airTick > 0;
		wallNote = $"{obstacle.Type}:{obstacle.Height:0.0}:{obstacle.Distance:0.0}{(window ? "w" : "")}";
		float fallingSpeed = airVelocity.z; bool moving = new Vector2( airVelocity.x, airVelocity.y ).Length > 0.1f;
		if ( window && airSeq is not null && WallClimbAllowed( fallingSpeed, here ) && fallingSpeed > 0 && !held.Duck ) return BeginWall( true, here, airVelocity, dt );
		// round a corner by its pole, between the two (CatalystFaith.CornerSwing.cs; the Springboard node has its own place for it)
		if ( !springboarding && CornerFromAir( here, airVelocity, dt ) is { } round ) return round;
		if ( !window ) return null;
		if ( moving && WallrunAllowed( fallingSpeed ) ) return BeginWall( false, here, airVelocity, dt );
		return null;
	}

	Vector3 BeginWall( bool climb, Vector3 here, Vector3 airVelocity, float dt, bool low = false )
	{
		var setting = FaithDrivers.Walls.GetValueOrDefault( climb ? "WallclimbDriver" : low ? "WallrunDriverLow" : "WallrunDriver" );
		if ( setting is null ) return airVelocity * Metre;
		var o = wallObstacle; float yawWas = BodyYaw();   // from the node she comes from, so before it is left
		// the node's tags on entry: wall-run: PreviousObstacle.Normal := Obstacle.Normal, WallRun += 1, HasJumped := false, CurrentMove 8;
		// wall-climb: AnyType += 1, WallClimb += 1. The driver's start counts the wall-run in AnyType (WallrunDriver only). The WallrunLow node
		// (read 2026-12-21): PreviousObstacle.Normal := Wallrun.Obstacle.Normal, AnyType += 1 and WallRun += 1 by its own tags, CurrentMove 8,
		// HasJumped left as it is; its WallrunDriverLow binds no ConsecutiveWallruns state (never the "second" values) and takes
		// MovementSystem.Obstacle.* (the Fall node has just copied them into Wallrun.Obstacle.*, so the same here)
		previousWallNormal = o.Normal;
		int before = runsAny;
		if ( climb ) { runsAny++; runsClimb++; currentMove = 4; }
		else if ( low ) { runsAny++; runsWall++; currentMove = 8; }
		else { runsWall++; hasJumped = false; runsAny++; currentMove = 8; }
		wall = FaithWallrun.Begin( setting, climb ? ObstacleWall : o.Type, G( o.Normal ), G( o.Position / Metre ), G( here / Metre ), jumpStart.z / Metre, G( airVelocity ), climb || low ? 0 : before );
		climbs = climb; wallLow = low; wallTick = 0; LayerHolds( Holding.Wall, o.Thing, o.Shape ); arc = null; meant = null; airSeq = null; falls = false; landPrepare = 0;
		wallSeq = FaithPoses.Sequence( climb ? "WallRunVerticalSeq" : FaithPoses.Table( low ? "WallrunLowDatabase" : "WallrunDatabase" )?.PickGame( n => o.Type ) );
		wallYaw = yawWas;   // her trajectory goes on from where it faces: the driver turns it (WallTurn)
		Change( 10 ); shows = Shows.Wall; node = -1;
		return WallStep( here, dt );
	}

	static float YawOf( Vector3 v ) => MathF.Atan2( v.y, v.x ) * 180 / MathF.PI;

	/// <summary>
	/// s&amp;box to the game's own frame and back, by the rotation the level uses ((x, y, z) -> (z, x, y)): the wall-run's cross products
	/// keep their sides. (F / S of the walking and falling drivers swap two axes, a mirror; those drivers do not care which side is which.)
	/// </summary>
	static System.Numerics.Vector3 G( Vector3 v ) => new( v.y, v.z, v.x );
	static Vector3 Gs( System.Numerics.Vector3 g ) => new( g.Z, g.X, g.Y );

	/// <summary>
	/// A wall-run or wall-climb tick: the driver's velocity, HasWall from a probe toward the wall (0x142eeb4d0: 0.32 m up, out to 0.7 m,
	/// faces within 45 deg, a wall-run's face within MaximumAngleDelta of square to the run), and the node's ways out: Jump (wall-run, Space
	/// in JumpBranch), Fall (no wall, not moving, Ctrl held, stick let go, or at EndBranch), the floor (LandConduit).
	/// </summary>
	Vector3 WallStep( Vector3 here, float dt )
	{
		wallTick += dt * 60; wall.Elapsed += dt; if ( !climbs ) wallTimestamp = Time.Now; // the TimestampTag is the wall-run nodes' (not WallClimb's)
		bool open = wallSeq is null || wallSeq.Open( "JumpBranch", wallTick );
		bool ended = wallSeq is null ? wall.Elapsed >= wall.Time : wallTick >= wallSeq.Ticks || wallSeq.Open( "EndBranch", wallTick );
		bool stick = held.Move.Length > 1.5e-5f;
		void LandOn( Vector3 v ) { LeaveWall(); airborne = false; velocity = v with { z = 0 }; Land( here, Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward, Rotation.FromYaw( Controller.EyeAngles.yaw ).Right, Vector3.Zero ); }
		if ( climbs )
		{
			// the WallClimb node's ways out, in its order (read 2026-12-21): WallClimb180 IF Input.Turn180Buffered (JumpBranch), Vault (its entry),
			// WallClimbShiftRight / Left (DashOutBranch; their entries Input.DashEnter & Input.RightDashLS / LeftDashLS), LandConduit (JumpBranch),
			// Hang IF HasLedge & !Input.LeftStickBack, Fall IF Input.CrouchHold (JumpBranch), Fall (EndBranch). No way out for a lost wall: the
			// WallclimbDriver binds no HasWall (the probe below only lays the plane). The analysis runs as she climbs.
			var cv = Gs( wall.Velocity( G( here / Metre ), dt ) ); // her velocity this tick, for the checks
			AnalyzeForVault( here, cv, held.Move.Length, FaithDrivers.StickAngle( held.Move.x, -held.Move.y ) );
			// Input.Turn180Buffered: Q (its own matcher, the same button); the buffering is not traced: a press this update, as Input.Jump.Buffered
			if ( open && TurnPressed && BeginWallMove( WallMoves.Turn180, here, cv, dt ) is { } turned ) return turned;
			if ( VaultEntry( here, cv.z, new Vector2( cv.x, cv.y ).Length ) && BeginVault( here, cv ) ) { wall = null; wallSeq = null; return VaultStep( here, dt ); }
			// on the keyboard Input.RightDashLS / LeftDashLS are D / A held (keys 32 / 30, MatchType 2): s&box's move input y < -0.5 / > 0.5
			if ( wallSeq is not null && wallSeq.Open( "DashOutBranch", wallTick ) && DashPressed && (held.Move.y < -0.5f || held.Move.y > 0.5f)
				&& BeginWallMove( held.Move.y < -0.5f ? WallMoves.ShiftRight : WallMoves.ShiftLeft, here, cv, dt ) is { } shifted ) return shifted;
			if ( open && Floor() is not null && cv.z <= 0 ) { LandOn( cv ); return velocity * Metre; }
			if ( held.Move.x >= -0.5f && HangEntry( here, cv ) && BeginHang( here, cv, false ) ) { wall = null; wallSeq = null; return HangStep( here, dt ); }
			if ( open && held.Duck || ended ) { LeaveWall(); return FallFrom( here, cv, dt, keepsStart: true ); }
			// then Ladder / Pipe ahead (facing it; any time: CatalystFaith.Rails.cs)
			if ( RailAhead( here, cv, "wall-climb" ) is { } onRailC ) return onRailC;
			if ( wall.Elapsed > wall.AlignTime ) HasWall( here ); // the plane from the face (0x142eeb4d0), no way out
			WallTurn( YawOf( -Gs( wall.Normal ) ), dt );
			var vc = Gs( wall.Velocity( G( here / Metre ), dt ) ); velocity = vc; return vc * Metre;
		}
		// through the align time the driver does not look for the wall (HasWall stays true) and pulls her onto the plane 0.32 m off it;
		// after it each tick's probe takes the wall's face and her own place as the plane (0x142f11ad0 / 0x142eeb4d0)
		bool hasWall = wall.Elapsed <= wall.AlignTime || HasWall( here );
		var v = Gs( wall.Velocity( G( here / Metre ), dt ) );
		bool moving = new Vector2( v.x, v.y ).Length > 0.1f;
		// the Wallrun and WallrunLow nodes' ways out, in their order (read 2026-12-21): in JumpBranch Fall IF
		// !Wallrun.HasWall, !Character.IsMoving, Input.CrouchHold; Jump IF Input.Jump; Fall IF !Input.Moving; LandConduit IF !Input.Jump; Fall at EndBranch
		// before all of them, in JumpBranch, round a corner by its pole on the side she runs on (CatalystFaith.CornerSwing.cs)
		if ( open && !climbs && CornerSwing( here, v, dt, wall.Side == ObstacleWallLeft, wallLow ? "low wall-run" : "wall-run" ) is { } round ) return round;
		if ( open && (!hasWall || !moving || held.Duck) ) { LeaveWall(); return FallFrom( here, v, dt ); }
		if ( open && JumpPressed ) { LeaveWall(); return WallJump( here, v, dt ); }
		if ( open && !stick ) { LeaveWall(); return FallFrom( here, v, dt ); }
		if ( open && Floor() is not null && v.z <= 0 ) { LandOn( v ); return velocity * Metre; }
		if ( ended ) { LeaveWall(); return FallFrom( here, v, dt ); }
		// then Pipe / Ladder ahead (Forward.CanEnter alone, any time; the Wallrun node has its bars and zip lines between the two)
		if ( RailAhead( here, v, wallLow ? "low wall-run" : "wall-run", faces: false ) is { } onRailW ) return onRailW;
		// the Wallrun node (not the low one) into the bars, any time: its way asks for nothing itself, the bars' own first ways do (read 2026-12-24)
		if ( !wallLow && IntoBar( here, v, dt, "wall-run", false, false, neither: true ) is { } onBar ) return onBar;
		if ( !wallLow && IntoZip( here, v, dt, "wall-run" ) is { } onZip ) return onZip;   // and a zip line, any time (CatalystFaith.Zipline.cs)
		WallTurn( YawOf( Gs( wall.Along ) ), dt );
		velocity = v;
		return v * Metre;
	}

	/// <summary>
	/// The driver turns her trajectory along the run, or to the wall as she climbs it (0x142ef6da0, read 2026-12-25): by its RotationSpeed, eased in over
	/// its AlignTime and out over the last 40 deg - so she nears it and stays a little turned to the wall all along, never quite beside it: what a
	/// ladder or a pipe grabbed out of a wall-run tells its side by (RailDriverStart). MaximumAngleDelta is not in it.
	/// </summary>
	void WallTurn( float want, float dt )
	{
		float left = Wrap( want - wallYaw ), step = wall.RotationSpeed * 180 / MathF.PI * dt * (wall.AlignTime > 0 ? Math.Clamp( wall.Elapsed / wall.AlignTime, 0, 1 ) : 1) * Math.Clamp( MathF.Abs( left ) / 40, 0, 1 );
		float was = wallYaw; wallYaw += Math.Clamp( left, -step, step ); LookFollows( was, wallYaw );
	}

	bool HasWall( Vector3 here )
	{
		var n = Gs( wall.Normal ); var from = here + Vector3.Up * 0.32f * Metre;
		var tr = Scene.Trace.Sphere( 0.13f * Metre, from, from - n * 0.7f * Metre ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		if ( !tr.Hit || tr.StartedSolid || Vector3.Dot( tr.Normal, n ) <= 0.707f ) return false;
		if ( !climbs )
		{
			float angle = MathF.Acos( Math.Clamp( Vector3.Dot( tr.Normal, Gs( wall.Along ) ), -1, 1 ) ) * 180 / MathF.PI;
			if ( angle > 180 || angle < 90 - wall.MaximumAngleDelta ) return false;
		}
		// not onto a face she may not run on: its flag, or an exclusion volume where it was hit (0x142eeb4d0)
		if ( (TraversalFlags.Of( tr ) & TraversalFlags.Wallrun) != 0 || (PamMovementExclusionEntity.At( Scene, tr.HitPosition ) & PamMovementExclusionEntity.Wallrun) != 0 ) return false;
		wall.Normal = G( tr.Normal ); wall.PlanePoint = G( here / Metre ); LayerHolds( Holding.Wall, tr.GameObject, tr.Collider );
		return true;
	}

	void LeaveWall() { if ( !climbs ) currentMove = 0; wall = null; wallSeq = null; wallLow = false; if ( shows == Shows.Wall ) shows = Shows.Air; } // the Wallrun node's CurrentMove resets on leave

	/// <summary>Off the wall falling: the Fall node (FallingDriver, her own speed).</summary>
	Vector3 FallFrom( Vector3 here, Vector3 v, float dt, bool keepsStart = false )
	{
		var setting = FaithDrivers.Falls.GetValueOrDefault( "FallingDriver" );
		airborne = true; if ( !keepsStart ) { jumpStart = here; jumpStartZ = here.z; }
		arc = FaithArc.Begin( setting, F( here / Metre ), F( v ), F( Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward ), FaithDrivers.Gravity ); arc.Up = v.z;
		meant = null; airSeq = null; falls = true; airTick = 0; fallX = 0; Change( 10 ); shows = Shows.Air;
		arc.Time += dt; var to = S( arc.At( arc.Time ) ) * Metre; meant = to; return (to - here) / dt;
	}

	/// <summary>
	/// The jump off a wall-run: the Jump node from the Wallrun node, MovementSystem.JumpDatabase with CurrentMove 8 (WallRun) and
	/// Wallrun.Obstacle.Type (WallrunJumpRightSeq / WallrunJumpLeftSeq: WallrunJumpDriver, 1.1 m, her own speed). How the driver's
	/// UseLookDirAngleLimit (180) turns the take-off is not decoded: she takes off along her velocity, as the traced jump start does.
	/// </summary>
	Vector3 WallJump( Vector3 here, Vector3 v, float dt )
	{
		var setting = FaithDrivers.Falls.GetValueOrDefault( "WallrunJumpDriver" ) ?? FaithDrivers.Falls.GetValueOrDefault( "JumpFastDriver" );
		airborne = true; jumpStart = here; hasJumped = true; jumpStartZ = here.z; rollTaps = 0;
		arc = FaithArc.Begin( setting, F( here / Metre ), F( v with { z = 0 } ), F( Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward ), FaithDrivers.Gravity );
		meant = null; var flat = v with { z = 0 };
		airSeq = JumpSequence( flat.Length, 0, 8, wallObstacle.Type ); falls = false; airTick = 0; Change( 15 ); shows = Shows.Air;
		Controller.PreventGrounding( 0.2f );
		arc.Time += dt; var to = S( arc.At( arc.Time ) ) * Metre; meant = to; return (to - here) / dt;
	}

	/// <summary>Query.ResetMoves (the Locomotion node, and the bar, ladder and pipe ones): the consecutive wall-run counts back to 0.</summary>
	void ResetMoves() { runsAny = 0; runsWall = 0; runsClimb = 0; }
}

// Faith's jump assist and late jump, from the game's code and data (traced 2026-12-20; FAITH_MAP 2k-c):
// - every frame the obstacle analysis finds nothing ahead, it looks for the jump ledge (0x142f12b00, CatalystFaith.Walls.cs JumpLedge):
//   with no floor 2.5 m ahead, the edge between her and that point, or the one she has just run off. That is Obstacle.Type 7
//   (AssistLedge), MovementSystem.HasJumpLedge (kernel), and its place JumpLedgePosition (MovementSystem.Obstacle.Position).
// - a jump's take-off (0x142f4a280): with a jump ledge within the jump driver's AllowedJumpAssistDistance, or behind her, the jump also
//   takes off from the ledge, and she is blended onto that arc by its apex (FaithArc.Assist).
// - the Fall node into Jump IF Input.Jump & MovementSystem.HasJumpLedge in the LateJump window: the fall clip's first 10 ticks
//   (JumpFallSeq, FallBlendSpace's master; CrouchFallSeq and SlideFallSeq the same).
public sealed partial class CatalystFaithMode
{
	/// <summary>The jump ledge from this frame's analysis, as the jump driver reads it (HasJumpLedge, JumpLedgePosition), onto a new jump's arc.</summary>
	void JumpAssist( Vector3 here )
	{
		if ( arc is null || obstacle.Type != ObstacleAssistLedge ) return;
		if ( arc.Assist( F( obstacle.Position / Metre ), F( here / Metre ) ) ) assistNote = $"assist: ledge {(obstacle.Position - here).Length / Metre:0.00} m, scale {arc.TimeScale:0.00}, apex {arc.ApexTime:0.00} s";
	}

	string assistNote = "-";

	/// <summary>The Fall node's LateJump window: open while the fall clip's LateJump branch is (JumpFallSeq's tags).</summary>
	bool LateJumpOpen() => falls && airSeq is null && (fallSeq ?? FaithPoses.Sequence( "JumpFallSeq" )) is { } q && q.Open( "LateJump", airTick );

	/// <summary>
	/// The jump out of a fall: the Jump node, the jump table by her speed and CurrentMove (1 after running off a ledge: the Locomotion node's
	/// value stays; 0 after a wall-run, whose node resets it on leaving), helped from the jump ledge. The driver: the picked sequence's own
	/// DriverTag (every jump sequence has one), else the one for her speed.
	/// </summary>
	Vector3? LateJump( Vector3 here, Vector3 ahead, Vector3 right, Vector3 airV, float dt, int move = 1, string why = "late jump" )
	{
		var flatV = airV.WithZ( 0 ); float sp = flatV.Length;
		float mAngle = sp > 1e-3f ? MathF.Atan2( Vector3.Dot( flatV, right ), Vector3.Dot( flatV, ahead ) ) : 0;
		var picked = JumpSequence( sp, mAngle, move );
		var setting = FaithDrivers.Falls.GetValueOrDefault( SequenceFallingDriver( picked ) ?? FaithDrivers.JumpDriver( sp ) ); if ( setting is null ) return null;
		arc = FaithArc.Begin( setting, F( here / Metre ), F( flatV ), F( ahead ), FaithDrivers.Gravity ); meant = null;
		JumpAssist( here );
		jumpStartZ = here.z; jumpStart = here; hasJumped = true; currentMove = 2; rollTaps = 0; seq = null; landPrepare = 0;
		airSeq = picked; falls = false; airTick = 0; fallX = mAngle;
		if ( airSeq is not null ) { Change( 15 ); shows = Shows.Air; node = -1; }
		else ShowClip( TakeOff( setting.Name ), false, Loop( setting.Name ), 15 );
		ticksDue = 0; turnDue = 0; assistNote = $"{why} ({picked?.Name}, {setting.Name}); " + assistNote;
		arc.Time += dt * arc.TimeScale; var to = S( arc.At( arc.Time ) ) * Metre; meant = to;
		return (to - here) / dt;
	}
}

// The wall-climb's 180 turn and shifts, the low wall-run and the late jump off a wall-run (traced 2026-12-21; FAITH_MAP 2n): the nodes'
// tags and ways out read from the data, the drivers as their tags name them.
public sealed partial class CatalystFaithMode
{
	enum WallMoves { None, Turn180, ShiftLeft, ShiftRight }
	WallMoves wallMove; Vector3 wallMoveAt; float wallMoveYaw; string wallMoveNote = "-";

	/// <summary>
	/// Into WallClimb180 (WallRunVertical180TurnSeq) or WallClimbShiftLeft / Right (their sequences of the same names), from the wall-climb: the
	/// nodes' tags (CurrentMove 4; the shifts IntoHangFromMove 4 and ConsecutiveWallruns.AnyType += 5, so no wall move follows until the counts
	/// are reset) and their driver, AnimationStandCollisionDriver: the clip's own motion, along its trajectory laid where she is (her body's
	/// yaw now is the path's facing at its start). WallClimb180's camera: its node's steering tag (mode 3, pitch -35..10, yaw -45..45 about
	/// her body) pulls the look round as her body turns (LookLimit).
	/// </summary>
	Vector3? BeginWallMove( WallMoves m, Vector3 here, Vector3 v, float dt )
	{
		string name = m == WallMoves.Turn180 ? "WallRunVertical180TurnSeq" : m == WallMoves.ShiftLeft ? "WallClimbShiftLeft" : "WallClimbShiftRight";
		if ( FaithPoses.Sequence( name ) is not { Path: { Length: > 1 } path } q ) { wallMoveNote = $"no {name}"; return null; }
		currentMove = 4; if ( m != WallMoves.Turn180 ) runsAny += 5;
		wallMoveYaw = wallYaw - path[0].Facing; wallMoveAt = here - Rotation.FromYaw( wallMoveYaw ) * new Vector3( path[0].X, path[0].Y, path[0].Z ) * Metre;
		wall = null; climbs = false; wallMove = m; wallSeq = q; wallTick = 0; arc = null; meant = null; velocity = v;
		Change( 10 ); shows = Shows.Wall; node = -1; wallMoveNote = name;
		return WallMoveStep( here, dt );
	}

	/// <summary>
	/// A tick of the 180 turn or a shift. WallClimb180's ways out: Jump IF Input.Jump (JumpBranch 20..58: a buffered window, read as a press
	/// this update), Fall (EndBranch 58); its sequence's FallingDriver tag from tick 55 takes over from the clip's motion. The shifts': Hang
	/// (its entry; the analysis runs), Fall (EndBranch 42).
	/// </summary>
	Vector3 WallMoveStep( Vector3 here, float dt )
	{
		float before = wallTick; wallTick += dt * 60; var q = wallSeq; var path = q.Path; bool turn = wallMove == WallMoves.Turn180; var v = velocity;
		if ( turn && JumpPressed && q.Open( "JumpBranch", wallTick ) ) { EndWallMove(); return Jump180( here, v, dt ); }
		if ( !turn )
		{
			AnalyzeForVault( here, v, held.Move.Length, FaithDrivers.StickAngle( held.Move.x, -held.Move.y ) );
			if ( HangEntry( here, v ) && BeginHang( here, v, false ) ) { EndWallMove(); return HangStep( here, dt ); }
		}
		// EndBranch is a point (58 / 42): taken when this step crosses it
		if ( wallTick >= q.Ticks || q.Open( "EndBranch", wallTick ) || q.Crossed( "EndBranch", before, wallTick ) ) { EndWallMove(); return FallFrom( here, v, dt ); }
		// the shifts' Ladder / Pipe ahead (facing it; any time, after Hang and Fall: CatalystFaith.Rails.cs); WallClimb180 has none
		if ( !turn && RailAhead( here, v, "wall-climb shift" ) is { } onRail ) return onRail;
		if ( q.DriverAt( wallTick ) is { } d && d.StartsWith( "FallingDriverAsset:" ) )
		{
			if ( arc is null )
			{
				var setting = FaithDrivers.Falls.GetValueOrDefault( d["FallingDriverAsset:".Length..].Split( '|' )[0] ) ?? FaithDrivers.Falls.GetValueOrDefault( "FallingDriver" );
				arc = FaithArc.Begin( setting, F( here / Metre ), F( v ), F( Rotation.FromYaw( wallYaw ).Forward ), FaithDrivers.Gravity ); arc.Up = v.z;
			}
			arc.Time += dt; var to = S( arc.At( arc.Time ) ) * Metre; meant = to; velocity = (to - here) / Metre / dt; return (to - here) / dt;
		}
		var p = path[Math.Clamp( (int)MathF.Round( wallTick ), 0, path.Length - 1 )];
		var want = wallMoveAt + Rotation.FromYaw( wallMoveYaw ) * new Vector3( p.X, p.Y, p.Z ) * Metre;
		float wasYaw = wallYaw; wallYaw = wallMoveYaw + p.Facing; LookFollows( wasYaw, wallYaw ); velocity = (want - here) / Metre / dt;
		return (want - here) / dt;
	}

	/// <summary>
	/// The wall nodes' own camera constraints, where their sequences have none at the tick: WallClimb180's steering tag (pitch -35..10, yaw -45..45),
	/// WallrunLow's by side (TagEnable MovementSystem.IsWallrunRight / IsWallrunLeft: a CameraConstraintTag and a steering tag's each, on at once;
	/// INFERRED: the later one in the node's list counts, as everywhere the mount takes one tag - how the game joins two is not traced).
	/// </summary>
	FaithSequence.Limit WallNodeLimit()
	{
		bool On( string s ) => s switch { "MovementSystem.IsWallrunRight" => wall?.Side == ObstacleWallRight, "MovementSystem.IsWallrunLeft" => wall?.Side == ObstacleWallLeft, _ => false };
		return wallMove == WallMoves.Turn180 ? FaithPoses.GameNode( "WallClimb180 Node" )?.LimitAt( 0 ) : wallLow ? FaithPoses.GameNode( "WallrunLow Node" )?.LimitAt( 0, On ) : null;
	}

	void EndWallMove() { wallMove = WallMoves.None; wallSeq = null; arc = null; meant = null; if ( shows == Shows.Wall ) shows = Shows.Air; }
	
	/// <summary>
	/// Her look follows her trajectory's own turn (read 2026-12-21: 0x142f2a130 puts in feature +0xdfc the trajectory joint's yaw in the pose
	/// (0x142f1dbe0) less Character.Yaw, the facing of the last update; 0x142f2c410 adds it to the look's yaw in steering modes 0, 2, 3 and 4,
	/// not 1): what a driver or a clip turns her by turns her view as well. Applied where the mount's body yaw is that trajectory: the wall moves
	/// (the Wallrun node's mode 2, WallrunLow's and WallClimb180's 3, the shifts' default 3, the wall-climb's sequence). Elsewhere not yet: the
	/// hang idle turns her body as a stand-in (the game's trajectory stays), and the vault, landing, pair and dash yaws are not checked against it.
	/// </summary>
	void LookFollows( float before, float after )
	{
		if ( Controller is null ) return; float d = Wrap( after - before ); if ( MathF.Abs( d ) < 1e-4f ) return;
		var a = Controller.EyeAngles; a.yaw += d; Controller.EyeAngles = a;
		// the camera constraint takes the mouse's own turn only (0x142f2b4f0: feature +0xe14), not this one (+0xdfc, added by the look update)
		if ( !float.IsNaN( lookYawLast ) ) lookYawLast += d;
	}

	/// <summary>
	/// The jump from WallClimb180: the Jump node, MovementSystem.JumpDatabase with CurrentMove 4 (WallClimb180's tag) -> JumpWallrunVertical180Seq,
	/// whose own DriverTag (WallclimbJump180Driver, look limit 180: along her look) makes the arc. Wallrun.Obstacle.Type 3: the stand-in every
	/// jump here uses (every ordinary row asks for 3 or 4; its writer is not traced).
	/// </summary>
	Vector3 Jump180( Vector3 here, Vector3 v, float dt )
	{
		var flat = v.WithZ( 0 ); float sp = flat.Length; var look = Rotation.FromYaw( Controller.EyeAngles.yaw );
		float mAngle = sp > 1e-3f ? MathF.Atan2( Vector3.Dot( flat, look.Right ), Vector3.Dot( flat, look.Forward ) ) : 0;
		var q = JumpSequence( sp, mAngle, 4, 3 );
		var setting = FaithDrivers.Falls.GetValueOrDefault( SequenceFallingDriver( q ) ?? "WallclimbJump180Driver" ) ?? FaithDrivers.Falls.GetValueOrDefault( "JumpFastDriver" );
		airborne = true; jumpStart = here; jumpStartZ = here.z; hasJumped = true; rollTaps = 0; currentMove = 2; seq = null; landPrepare = 0;
		arc = FaithArc.Begin( setting, F( here / Metre ), F( flat ), F( look.Forward ), FaithDrivers.Gravity ); meant = null;
		airSeq = q; falls = false; airTick = 0; fallX = mAngle; Change( 15 ); shows = Shows.Air; node = -1; wallMoveNote = $"jump {q?.Name} ({setting?.Name})";
		Controller.PreventGrounding( 0.2f );
		arc.Time += dt; var to = S( arc.At( arc.Time ) ) * Metre; meant = to; return (to - here) / dt;
	}

	/// <summary>A jump sequence's own FallingDriver (its DriverTag at tick 0), or null.</summary>
	static string SequenceFallingDriver( FaithSequence q ) => q?.DriverAt( 0 ) is { } d && d.StartsWith( "FallingDriverAsset:" ) ? d["FallingDriverAsset:".Length..].Split( '|' )[0] : null;
}
