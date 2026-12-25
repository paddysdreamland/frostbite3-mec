using System;
using System.Linq;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Swinging round a corner by its pole (the SwingAroundCornerLeft / Right Nodes; traced 2026-12-24, C:/FrostbitePort/reference/faith_map/
// splines/SPLINE_MAP.md 10):
// - found by the SwingAround query (search 0x142f13980, 0x142f424d0): 1 m round a point 1 m ahead and 1.8 m up along her look, corner poles and
//   pipes alike, the nearest wins (a nearer pipe hides the pole);
// - the way out is whichever of the pole's two exits (its normal turned by ExitAngle0 / 1) she faces more; Right when the pole is on her right;
// - it plays SwingAroundCorner(Left|Right)90Seq (60 ticks): the SwingAroundAlignDriver (WarpTrajectoryDriver) holds the clip's Connect joint on
//   the pole, turned to the exit, the height left to the clip; from tick 42 the JumpSwingAroundCornerDriver throws her off (6 m/s, -9 m/s^2);
//   Fall at EndBranch, Locomotion on a floor in JumpBranch.
// Ways in: the Jump node (SwingAroundBranch, while she rises), JumpFromSplineOrHang and the wall-runs (JumpBranch; the wall-run's side = the
// swing's), the Springboard (any time), a pipe (Jump in SwingCornerOut). JumpThroughGlass, a way out, is not built.
// INFERRED: how she gets onto the pole - the driver has no window of its own that grows, so she goes from the move she was in to the pole by
// the weight of the change's blend, the move she left going on under it as its pose does.
public sealed partial class CatalystFaithMode
{
	FaithSequence around; bool aroundLeft; float aroundTick, aroundYaw, aroundYawFrom, aroundExit, aroundRest, aroundTime; Vector3 aroundHit, aroundFrom, aroundVelocity; bool aroundFalls;
	string aroundNote = "-";
	string CornerNode => aroundLeft ? "SwingAroundCornerLeft Node" : "SwingAroundCornerRight Node";

	/// <summary>SplineSystem.SwingAround's result: the pole's point, the exit's yaw, and the side (ExtendedType SwingAroundLeft / Right).</summary>
	readonly record struct CornerFound( CatalystRails.Line Line, Vector3 At, float ExitYaw, bool Left );

	CornerFound? FindCorner( Vector3 here )
	{
		var look = Rotation.FromYaw( Controller.EyeAngles.yaw ); var centre = here + look * new Vector3( 1, 0, 1.8f ) * Metre;
		if ( PamGameSplineEntity.Nearest( Scene, centre, Metre, GameSplineType.SwingAround ) is not { } hit || hit.Line.Spline is not { } pole ) return null;
		if ( NearestLine( centre, Metre, false, true, railLine ) is { } pipe && pipe.Distance < hit.Distance ) return null;
		// her body beside it, 0.3 to 1.5 m up: past an end of the pole it is dropped
		var body = here.WithZ( Math.Clamp( hit.Point.z, here.z + 0.3f * Metre, here.z + 1.5f * Metre ) ); var ab = hit.Line.B - hit.Line.A;
		float t = Vector3.Dot( body - hit.Line.A, ab ) / ab.LengthSquared; if ( t < 0 || t > 1 ) return null;
		if ( Vector3.Dot( hit.Point - here, look.Forward ) < 0 ) return null;   // behind her
		var to = (hit.Point - body).Normal; if ( Vector3.Dot( hit.Line.Normal, to ) <= -0.34f ) return null;   // from outside, against the corner
		var tr = Scene.Trace.Ray( body, hit.Point ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water", "ladder" ).Run();
		if ( tr.Hit && (hit.Point - tr.HitPosition).Length > 0.16f * Metre ) return null;
		// the exits: the normal turned by the angle from the game's x towards z, which is s&box's yaw the other way round
		float normal = YawOf( hit.Line.Normal ), turn = 180 / MathF.PI; float Exit( float angle ) => normal - angle * turn;
		float a = Exit( pole.ExitAngle0 ), b = Exit( pole.ExitAngle1 ); var facing = TrajectoryForward;
		float exit = Vector3.Dot( Rotation.FromYaw( a ).Forward, facing ) >= Vector3.Dot( Rotation.FromYaw( b ).Forward, facing ) ? a : b;
		bool right = Wrap( YawOf( (here - hit.Point).WithZ( 0 ) ) - normal ) > Wrap( exit - normal );
		return new CornerFound( hit.Line, hit.Point, exit, !right );
	}

	/// <summary>The Jump node's way (SwingAroundBranch, not falling) and the JumpFromSplineOrHang node's (JumpBranch).</summary>
	Vector3? CornerFromAir( Vector3 here, Vector3 v, float dt )
	{
		if ( airSeq is null || ReferenceEquals( airSeq, crouchJumpOn ) ) return null; bool offHang = JumpsOff( airSeq );
		if ( offHang ? !airSeq.Open( "JumpBranch", airTick ) : v.z < 0 || !airSeq.Open( "SwingAroundBranch", airTick ) ) return null;
		return CornerSwing( here, v, dt, null, offHang ? "jump from spline or hang" : "jump" );
	}

	/// <summary>Into the SwingAroundCorner node of the pole's side; `side` (wall-runs): only when it is this one (true = left).</summary>
	Vector3? CornerSwing( Vector3 here, Vector3 v, float dt, bool? side, string from )
	{
		if ( FindCorner( here ) is not { } f || (side is { } s && s != f.Left) ) return null;
		if ( FaithPoses.Sequence( f.Left ? "SwingAroundCornerLeft90Seq" : "SwingAroundCornerRight90Seq" ) is not { } q ) { aroundNote = "no sequence"; return null; }
		float yaw = BodyYaw(); bool wasArc = arc is not null; if ( rail != Rails.None ) EndRail();
		hang = Hangs.None; hangSeq = null; vault = null; wall = null; wallSeq = null; wallLow = false; wallMove = WallMoves.None; arc = null; meant = null; airSeq = null; falls = false; landPrepare = 0;
		springboarding = false; coiled = false; coilArc = null; seq = null; seqSteers = false; ducks = Ducks.None; slideToCrouchTick = -1; airborne = true;
		around = q; aroundLeft = f.Left; aroundTick = aroundTime = 0; aroundYaw = aroundYawFrom = yaw; aroundExit = f.ExitYaw; aroundHit = f.At; aroundFrom = here; aroundVelocity = v; aroundFalls = wasArc;
		aroundRest = ConnectModelT( q, q.Ticks ).Rotation.Angles().yaw;
		ResetMoves(); currentMove = 21;   // the node's tags: Query.ResetMoves, MovementSystem.CurrentMove 21
		Change( 10 ); shows = Shows.Corner; node = -1; aroundNote = $"{q.Name} from {from}, exit {Wrap( aroundExit ):0}, body {yaw:0}";
		return CornerStep( here, dt );
	}

	Vector3 CornerStep( Vector3 here, float dt )
	{
		aroundTick += dt * 60; aroundTime += dt; var q = around;
		var driver = q.Drivers.LastOrDefault( w => aroundTick >= w.From && aroundTick <= w.To && w.What.StartsWith( "FallingDriverAsset:" ) );
		// her trajectory's turn: Connect's yaw on the exit's (its turn in the clip counted from the clip's end, where it faces as she does)
		var ct = ConnectModelT( q, aroundTick ); float was = aroundYaw, want = aroundExit - Wrap( ct.Rotation.Angles().yaw - aroundRest ), w = Math.Clamp( fade, 0, 1 );
		aroundYaw = aroundYawFrom + Wrap( want - aroundYawFrom ) * w; LookFollows( was, aroundYaw );   // steering mode 2
		Vector3 to;
		if ( driver is not null )
		{
			if ( arc is null )
			{
				var setting = FaithDrivers.Falls.GetValueOrDefault( driver.What["FallingDriverAsset:".Length..].Split( '|', '@' )[0] ) ?? FaithDrivers.Falls.GetValueOrDefault( "FallingDriver" );
				arc = FaithArc.Begin( setting, F( here / Metre ), F( velocity.WithZ( 0 ) ), F( Rotation.FromYaw( aroundExit ).Forward ), FaithDrivers.Gravity );
				jumpStart = here; jumpStartZ = here.z; rollTaps = 0;
			}
			else if ( meant is { } m && here.Distance( m ) > 0.05f * Metre && lastHit is { } hit )
			{
				var slid = (S( arc.Dir ) * arc.Speed + Vector3.Up * (arc.Up + arc.Gravity * arc.Time)); slid -= hit * Vector3.Dot( slid, hit );
				var again = FaithArc.Begin( arc.Setting, F( here / Metre ), F( slid ), F( slid ), FaithDrivers.Gravity ); again.Up = slid.z; again.Speed = slid.WithZ( 0 ).Length; arc = again;
			}
			var look = Rotation.FromYaw( Controller.EyeAngles.yaw ); float magnitude = held.Move.Length, angle = FaithDrivers.StickAngle( held.Move.x, -held.Move.y );
			arc.Steer( F( magnitude > 1.5e-5f ? (look.Forward * MathF.Sin( angle ) + look.Right * MathF.Cos( angle )) * magnitude : Vector3.Zero ), F( here / Metre ), dt );
			var v = S( arc.Dir ) * arc.Speed + Vector3.Up * (arc.Up + arc.Gravity * arc.Time);
			// the ways out, in the node's order: Fall in EndBranch, [JumpThroughGlass: not built], Locomotion IF HasFloor in JumpBranch
			if ( q.Open( "EndBranch", aroundTick ) || aroundTick >= q.Ticks ) { EndCorner(); return FallFrom( here, v, dt ); }
			if ( q.Open( "JumpBranch", aroundTick ) && v.z <= 0 && Floor() is not null ) { EndCorner(); arc = null; meant = null; airborne = false; shows = Shows.Stand; Change( 15 ); velocity = v.WithZ( 0 ); return velocity * Metre; }
			arc.Time += dt; to = S( arc.At( arc.Time ) ) * Metre; meant = to; velocity = (to - here) / Metre / dt;
			return (to - here) / dt;
		}
		// Connect on the pole's point, in the plan only; the height goes on as the clip's own
		float rise = q.Path is { Length: > 0 } path ? path[Math.Clamp( (int)MathF.Round( aroundTick ), 0, path.Length - 1 )].Z - path[0].Z : 0;
		var aligned = (aroundHit - Rotation.FromYaw( aroundYaw ) * ct.Position).WithZ( aroundFrom.z + rise * Metre );
		var left = aroundFrom + aroundVelocity * Metre * aroundTime; if ( aroundFalls ) left += Vector3.Up * 0.5f * FaithDrivers.Gravity * aroundTime * aroundTime * Metre;
		to = Vector3.Lerp( left, aligned, w ); velocity = (to - here) / Metre / dt;
		aroundNote = $"{q.Name} {aroundTick:0} yaw {aroundYaw:0} exit {Wrap( aroundExit ):0} blend {w:0.00} connect {ct.Position.x / Metre:0.00},{ct.Position.y / Metre:0.00},{ct.Position.z / Metre:0.00}";
		// the align driver places her trajectory without a collision of its own: straight there (swept where a layer says there is no room for her)
		bool fits = true; LayerFits( to, ref fits ); if ( fits ) { WorldPosition = to; return Vector3.Zero; }
		return (to - here) / dt;
	}

	void EndCorner() { around = null; currentMove = 0; if ( shows == Shows.Corner ) shows = Shows.Air; }
}
