using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith's springboard, from the game's code and data (traced 2026-12-20; FAITH_MAP 2k):
// - the Springboard Processor (0x142f29960), every frame the obstacle analysis runs: with a valid move history (0x142f1eb30: back through her
//   last 10 moves, jumps / vaults / slides / rolls passed over, a walk / stand / default valid, a wall-climb / grab / wall-run / pipe /
//   balance / swing / hang / swing-around / springboard not) a vault ledge (type 6 or 10) she can stand on and vault is recorded
//   (0x142ee8d80: one within 0.5 m updated in place); the record nearest her whose face points against her facing is the sighting
//   (0x142f170c0): Springboard.Position / Normal / JumpStartPosition / Timestamp / ObstacleType;
// - Springboard.IsAllowed (kernel): within 1.5 m of it up or down, 0..1 m past its face, under 0.5 s old, 0.9..1.5 m above where her jump began;
// - the Jump node (in its JumpBranch window), the Fall node and the Locomotion node go to the Springboard node on Space held (Input.JumpHold)
//   with IsAllowed and a sighting; the Vault node on Space held in its SpringboardHoldBranch windows (Space pressed in SpringboardBranch)
//   with VaultToSpringboard.IsAllowed (0.9 m or more above the jump start, at most 1.5 unless a springboard ledge, her move a vault, the
//   vault's ledge one to stand on) - the vault copied its own obstacle into Springboard.* when it began;
// - the Springboard node: JumpStartPosition := her position, CurrentMove 22, Character.EnableCollision 0 (she is placed on the arc), the
//   Springboard Driver: entry speed = the higher of her speed now and her highest over the last 0.333 s (0x142f18090), t = clamp((entry - 3)
//   / (5.5 - 3), 0, 1), forward lerp(5.5, 7, t) m/s, jump height lerp(1.7, 2.8, t) m (her tweak), then a falling arc with air control;
//   VaultSpringboardSeq plays.
// Ours, said plainly: the records kept (8, the oldest replaced); the move tracker's time measure for older moves (0x142fbbec0) is not read;
// collision comes back once the node's branch window is open (tick 14, or its JumpBranch) and she falls; the jump-assist query that can
// lower the take-off toward a ledge is not built; the double-tap gesture is not built (Space held does it).
public sealed partial class CatalystFaithMode
{
	sealed class SpringboardRecord { public Vector3 Position, Normal, JumpStart; public float At; public int Type; }
	readonly List<int> moveRing = new(); readonly List<(float At, float Speed)> speedRing = new(); readonly List<SpringboardRecord> sbRecords = new();
	SpringboardRecord sbNow, sbVault; bool sbVaultCanStand, springboarding; int sbMoveWas = -1; string sbNote = "-";
	/// <summary>The checks near a sighted edge (past / up / age / air tick, w = the jump's JumpBranch window open): for the test course.</summary>
	readonly List<string> sbTrail = new();

	/// <summary>Each step: the move tracker's history (last 10 moves) and her speeds over the last third of a second.</summary>
	void SpringboardTrack( float dt )
	{
		int move = SoundMoveNow(); if ( move != sbMoveWas ) { moveRing.Add( move ); if ( moveRing.Count > 10 ) moveRing.RemoveAt( 0 ); sbMoveWas = move; }
		speedRing.Add( (Time.Now, velocity.WithZ( 0 ).Length) ); while ( speedRing.Count > 0 && Time.Now - speedRing[0].At > 0.34f ) speedRing.RemoveAt( 0 );
	}

	/// <summary>Springboard.HasValidHistory (0x142f1eb30).</summary>
	bool SpringboardHistory()
	{
		for ( int i = moveRing.Count - 1, seen = 0; i >= 0 && seen < 10; i--, seen++ )
		{
			int bit = moveRing[i] is >= 0 and < 32 ? 1 << moveRing[i] : 0;
			if ( (bit & 0x8003) != 0 ) return true; if ( (bit & 0x647930) != 0 ) return false;
		}
		return true;
	}

	/// <summary>The processor's record of the analysis's ledge (after AnalyzeForVault), off while she vaults (Springboard.Processor.Enabled 0).</summary>
	void SpringboardRecordNow( Vector3 here )
	{
		if ( shows == Shows.Vault || obstacle.Type is not (6 or 10) || !behind.CanStand || !behind.CanVault || !SpringboardHistory() ) return;
		var n = obstacle.Normal.WithZ( 0 ); if ( n.Length < 1e-4f ) return;
		var near = sbRecords.FirstOrDefault( r => r.Position.Distance( obstacle.Position ) < 0.5f * Metre );
		if ( near is null ) { if ( sbRecords.Count >= 8 ) sbRecords.Remove( sbRecords.MinBy( r => r.At ) ); sbRecords.Add( near = new SpringboardRecord() ); }
		(near.Position, near.Normal, near.JumpStart, near.At, near.Type) = (obstacle.Position, n.Normal, jumpStart, Time.Now, obstacle.Type);
	}

	/// <summary>The sighting: the record nearest her whose face points against where she faces (0x142f170c0).</summary>
	SpringboardRecord SpringboardPick( Vector3 here )
	{
		var facing = Rotation.FromYaw( Body.IsValid() ? Body.WorldRotation.Yaw() : WorldRotation.Yaw() ).Forward;
		return sbRecords.Where( r => Vector3.Dot( r.Normal, facing ) <= 1.52588e-05f ).MinBy( r => r.Position.DistanceSquared( here ) );
	}

	/// <summary>Springboard.IsAllowed (kernel), with the sighting.</summary>
	bool SpringboardAllowed( Vector3 here )
	{
		var r = sbNow = SpringboardPick( here ); if ( r is null ) return false;
		float up = MathF.Abs( here.z - r.Position.z ) / Metre, past = Vector3.Dot( (here - r.Position).WithZ( 0 ), r.Normal ) / Metre, rise = (r.Position.z - r.JumpStart.z) / Metre;
		sbNote = $"seen {rise:0.00} m, past {past:0.00}, up {up:0.00}, {Time.Now - r.At:0.00} s";
		if ( past > -1.5f && past < 0.6f && sbTrail.Count < 24 ) sbTrail.Add( $"{past:0.00}/{up:0.00}/{Time.Now - r.At:0.00}s/t{airTick:0}{(airSeq?.Open( "JumpBranch", airTick ) == true ? "w" : "")}" );
		return up < 1.5f && past >= -1 && past <= 0 && Time.Now - r.At < 0.5f && rise > 0.9f && rise <= 1.5f;
	}

	/// <summary>The Vault node copies its obstacle into Springboard.* as it begins (and turns the processor off).</summary>
	void SpringboardFromVault( Vector3 here )
	{
		sbVault = new SpringboardRecord { Position = obstacle.Position, Normal = obstacle.Normal.WithZ( 0 ).Normal, JumpStart = jumpStart, At = Time.Now, Type = obstacle.Type };
		sbVaultCanStand = behind.CanStand;   // Springboard.CanStand
	}

	/// <summary>VaultToSpringboard.IsAllowed (kernel).</summary>
	bool VaultToSpringboard()
	{
		if ( shows != Shows.Vault || sbVault is not { } r || !sbVaultCanStand ) return false; float rise = (r.Position.z - r.JumpStart.z) / Metre;
		return rise > 0.9f && (rise <= 1.5f || r.Type == 10);
	}

	/// <summary>The Springboard node: the driver's take-off from her entry speed, VaultSpringboardSeq, collision off while she rises.</summary>
	Vector3? BeginSpringboard( Vector3 here, float dt )
	{
		if ( FaithDrivers.Springboard is not { } st || FaithPoses.Sequence( "VaultSpringboardSeq" ) is not { } q ) return null;
		float entry = MathF.Max( velocity.WithZ( 0 ).Length, speedRing.Count > 0 ? speedRing.Max( s => s.Speed ) : 0 );
		float t = st.MaxScale > st.MinScale ? Math.Clamp( (entry - st.MinScale) / (st.MaxScale - st.MinScale), 0, 1 ) : 1;
		// the take-off (0x142f49500) asks the movement volumes (slot 2 = 0x143912fe0) for a Springboard arc (PamCustomArcEntityData, ArcType 0) that
		// holds Springboard.Position and faces along -Springboard.Normal (or is Bidirectional): found, its ForwardSpeed and JumpHeight are the
		// most, and the least is held to them (min(minimum, its value)); her entry speed still lerps between
		float minF = st.MinForward, maxF = st.MaxForward, minH = st.MinHeight, maxH = st.MaxHeight;
		var rec = shows == Shows.Vault ? sbVault : sbNow; var arcVolume = rec is null ? null : CatalystArcs.Find( 0, rec.Position, -rec.Normal );
		if ( arcVolume is not null ) { maxF = arcVolume.ForwardSpeed; minF = MathF.Min( minF, maxF ); maxH = arcVolume.JumpHeight; minH = MathF.Min( minH, maxH ); }
		var fall = new FaithFallSetting { Name = st.Fall.Name, MaxFallingSpeed = st.Fall.MaxFallingSpeed, AirControlSpeed = st.Fall.AirControlSpeed, AirControlMaximumAngle = st.Fall.AirControlMaximumAngle,
			UseLookDirAngleLimit = st.Fall.UseLookDirAngleLimit, ForwardSpeed = minF + (maxF - minF) * t, JumpHeight = minH + (maxH - minH) * t };
		var ahead = Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward;
		jumpStart = here; jumpStartZ = here.z; hasJumped = true;   // Character.JumpStartPosition := her position; Wallrun.HasJumped
		airborne = true; arc = FaithArc.Begin( fall, F( here / Metre ), F( velocity.WithZ( 0 ) ), F( ahead ), FaithDrivers.Gravity ); meant = null;
		vault = null; airSeq = q; falls = false; airTick = 0; landPrepare = 0; springboarding = true; sbVault = null; sbRecords.Clear();
		Change( 10 ); shows = Shows.Air; node = -1;
		sbNote = $"springboard: entry {entry:0.00} m/s, forward {fall.ForwardSpeed:0.00}, height {fall.JumpHeight:0.00}{(arcVolume is null ? "" : $" (arc volume: {arcVolume.ForwardSpeed:0.00} m/s, {arcVolume.JumpHeight:0.00} m)")}";
		return SpringboardFly( here, dt );
	}

	/// <summary>
	/// A step of the Springboard node: placed on the arc (Character.EnableCollision 0); once its branch window is open, the ways out of the
	/// Jump and Fall nodes, and collision again when she falls.
	/// </summary>
	Vector3 SpringboardFly( Vector3 here, float dt )
	{
		bool open = airSeq is null || airSeq.Open( "JumpBranch", airTick ) || airTick >= 14;
		var airV = S( arc.At( arc.Time ) - arc.At( MathF.Max( 0, arc.Time - dt ) ) ) / dt;
		if ( open )
		{
			// the Springboard node into Coil IF Input.CrouchHold in its JumpBranch window
			if ( CoilWanted( airV.z ) && BeginCoil( here, airV, dt ) is { } coilIn ) return coilIn;
			AnalyzeForVault( here, airV, held.Move.Length, FaithDrivers.StickAngle( held.Move.x, -held.Move.y ) );
			if ( VaultEntry( here, airV.z, new Vector2( airV.x, airV.y ).Length ) && BeginVault( here, airV ) ) { springboarding = false; return VaultStep( here, dt ); }
			if ( IntoBar( here, airV, dt, "springboard", true, true, floorAllowed: false ) is { } onBar ) return onBar;   // a bar ahead or a beam at her feet, however she comes (any time)
			if ( HangEntry( here, airV ) && BeginHang( here, airV, true ) ) { springboarding = false; return HangStep( here, dt ); }
			if ( IntoWall( here, airV, held.Move.Length, FaithDrivers.StickAngle( held.Move.x, -held.Move.y ), dt ) is { } onWall ) { springboarding = false; return onWall; }
		}
		// the Springboard node's Ladder / Pipe ahead (facing it; any time, after its Hang in VaultBranch: CatalystFaith.Rails.cs)
		// between the two, round a corner by its pole (any time as well: CatalystFaith.CornerSwing.cs)
		if ( RailAhead( here, airV, "springboard", pipes: false ) is { } onLadder ) return onLadder;
		if ( CornerSwing( here, airV, dt, null, "springboard" ) is { } round ) return round;
		if ( RailAhead( here, airV, "springboard", ladders: false ) is { } onRail ) return onRail;
		if ( IntoZip( here, airV, dt, "springboard" ) is { } onZip ) return onZip;   // and last a zip line (CatalystFaith.Zipline.cs)
		// the stick in the world, as the air step has it (airTick goes on in the pose's air case)
		var look = Rotation.FromYaw( Controller.EyeAngles.yaw ); float magnitude = held.Move.Length, angle = FaithDrivers.StickAngle( held.Move.x, -held.Move.y );
		var stick = magnitude > 1.5e-5f ? (look.Forward * MathF.Sin( angle ) + look.Right * MathF.Cos( angle )) * magnitude : Vector3.Zero;
		arc.Steer( F( stick ), F( here / Metre ), dt );
		arc.Time += dt;
		var to = S( arc.At( arc.Time ) ) * Metre;
		if ( open && arc.Up + arc.Gravity * arc.Time <= 0 ) springboarding = false;   // the Fall node: collision again
		velocity = (to - here) / Metre / dt; WorldPosition = to; meant = null;
		return Vector3.Zero;
	}
}

// Faith's coil, from the game's code and data (traced 2026-12-20; FAITH_MAP 2l):
// - into the Coil node IF Input.CrouchHold: from the Jump node and the Springboard node in their JumpBranch window, from the
//   JumpFromSplineOrHang node at any time; its entry Unlock.Coil (taken as unlocked, as the mount's other unlocks) and
//   !Character.HasNegativeFallingSpeed (still rising). Its tags: CurrentMove 7, Character.JumpStartPosition.LockFall 0,
//   Character.SkillRoll.InputCount 0, DriverTag Coil Driver, a camera constraint; it plays JumpCoilSeq (70 ticks; MoveOut 50..60,
//   EndBranch from 59).
// - the Coil Driver (runtime 0x142edfd90, update 0x142f085e0): two arcs from her place and velocity (horizontal speed at most 7 m/s,
//   along its direction; the vertical kept): A from her place, B the same from CoilHeight (0.64 m) higher. Her place is A blended into B by
//   min(coil ticks / CoilBlendInTicks, 1) (0x142f49fc0): she rises 0.64 m over her arc in 10 ticks, legs tucked. Moved by B's motion with
//   collision - the 0.48 m CharacterCapsule of radius 0.3 (character +0x1040) - and A's lift; no air control. CanBranchOutCoil
//   (MovementSystem.CanUnCoil) := coil ticks >= CoilBlendInTicks; Collided := the sweep hit.
// - out (all IF CanUnCoil): LandConduit (its entry HasFloor & !InAir), Hang (& !CrouchHold), Fall (& !CanNotStand) in EndBranch, or with
//   Ctrl let go in MoveOut.
public sealed partial class CatalystFaithMode
{
	FaithArc coilArc; float coilTicks, coilTime; bool coiled;

	/// <summary>The Coil node's entry: Ctrl held, still rising.</summary>
	bool CoilWanted( float upSpeed ) => held.Duck && upSpeed > 0 && FaithDrivers.Coil is not null && FaithPoses.Sequence( "JumpCoilSeq" ) is not null;

	Vector3? BeginCoil( Vector3 here, Vector3 airV, float dt )
	{
		if ( FaithDrivers.Coil is not { } cs || FaithPoses.Sequence( "JumpCoilSeq" ) is not { } q ) return null;
		var with = arc is null ? default : arc.Carry; var flat = airV.WithZ( 0 ) - S( with ); float sp = flat.Length;   // FaithArc.Carry stays apart
		var dir = sp > 1.5e-5f ? flat / sp : Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward;
		float h = MathF.Min( sp, 7 );   // the coil's speed cap (0x142edfd90)
		var fall = new FaithFallSetting { Name = "Coil Driver", MaxFallingSpeed = cs.MaxFallingSpeed };
		coilArc = new FaithArc { Setting = fall, Start = F( here / Metre ), Dir = F( dir ), TakeOffDir = F( dir ), Speed = h, Up = airV.z, Gravity = FaithDrivers.Gravity, Carry = with };
		coiled = true; coilTicks = 0; coilTime = 0; arc = null; meant = null; springboarding = false;
		currentMove = 7; rollTaps = 0;   // the Coil node's tags: CurrentMove 7, Character.SkillRoll.InputCount 0
		airSeq = q; falls = false; airTick = 0; Change( 10 ); shows = Shows.Air; node = -1;
		coilNote = $"coil: {sp:0.00} m/s in, up {airV.z:0.00} m/s";
		return CoilStep( here, dt );
	}

	string coilNote = "-";

	/// <summary>Her place on the coil at its clock: arc A lifted toward arc B (CoilHeight higher) by the blend-in.</summary>
	Vector3 CoilPlace() => S( coilArc.At( coilTime ) ) * Metre + Vector3.Up * FaithDrivers.Coil.Height * MathF.Min( coilTicks / FaithDrivers.Coil.BlendInTicks, 1 ) * Metre;

	/// <summary>A step of the Coil node; null when she leaves it this step (the air step goes on from a falling arc: lands, hangs or falls).</summary>
	Vector3? CoilStep( Vector3 here, float dt )
	{
		var cs = FaithDrivers.Coil;
		var vNow = (CoilPlace() - (coilTime > dt ? S( coilArc.At( coilTime - dt ) ) * Metre + Vector3.Up * cs.Height * MathF.Min( MathF.Max( 0, coilTicks - dt * 60 ) / cs.BlendInTicks, 1 ) * Metre : here)) / dt / Metre;
		// a hit: both arcs again from where she is, the velocity slid along what stopped her (0x142f4bb90; as the falling driver's restart -
		// INFERRED to match 0x142f4bd80, not read)
		if ( meant is { } m && here.Distance( m ) > 0.05f * Metre )
		{
			var push = lastHit is { } hit ? hit : (here - m).Normal;
			var slid = vNow - push * Vector3.Dot( vNow, push );
			float lift = cs.Height * MathF.Min( coilTicks / cs.BlendInTicks, 1 );
			var with = S( coilArc.Carry ); with = (with - push * Vector3.Dot( with, push )).WithZ( 0 );
			var flat = slid.WithZ( 0 ) - with; float sp = flat.Length;
			coilArc = new FaithArc { Setting = coilArc.Setting, Start = F( (here - Vector3.Up * lift * Metre) / Metre ), Dir = sp > 1.5e-5f ? F( flat / sp ) : coilArc.Dir, TakeOffDir = coilArc.TakeOffDir, Speed = sp, Up = slid.z, Gravity = coilArc.Gravity, Carry = F( with ) };
			coilTime = 0; vNow = slid; coilNote += "; hit";
		}
		// the ways out, all IF MovementSystem.CanUnCoil (coil ticks >= CoilBlendInTicks)
		if ( coilTicks >= cs.BlendInTicks )
		{
			bool landing = Floor() is { } below && below <= 0.1f * Metre && Vector3.Dot( floorNormal, vNow ) <= 0.001f;
			AnalyzeForVault( here, vNow, held.Move.Length, FaithDrivers.StickAngle( held.Move.x, -held.Move.y ) );
			bool falls2 = CanStand() && (airSeq.Open( "EndBranch", airTick ) || (!held.Duck && airSeq.Open( "MoveOut", airTick )));
			// in the node's order: Fall (EndBranch / MoveOut), LandConduit, Pipe / Ladder ahead (facing it, !Input.CrouchHold), Hang
			if ( !falls2 && !landing && !held.Duck && RailAhead( here, vNow, "coil" ) is { } onRail ) { coilNote += "; to a rail"; return onRail; }
			bool hangs = !held.Duck && HangEntry( here, vNow );
			if ( landing || hangs || falls2 )
			{
				coilNote += landing ? "; landed" : hangs ? "; to hang" : "; to fall";
				Uncoil( here, vNow ); return null;
			}
		}
		coilTicks += dt * 60; coilTime += dt;
		var to = CoilPlace(); meant = to;
		velocity = (to - here) / dt / Metre;
		return (to - here) / dt;
	}

	/// <summary>Out of the coil: a falling arc (the Fall node's FallingDriver) from where she is with the coil's velocity.</summary>
	void Uncoil( Vector3 here, Vector3 vNow )
	{
		var with = coilArc?.Carry ?? default; coiled = false; coilArc = null;
		var setting = FaithDrivers.Falls.GetValueOrDefault( "FallingDriver" );
		if ( setting is null ) return;
		var ahead = Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward;
		vNow -= S( with ); arc = FaithArc.Begin( setting, F( here / Metre ), F( vNow.WithZ( 0 ) ), F( ahead ), FaithDrivers.Gravity );
		arc.Up = vNow.z; arc.Speed = vNow.WithZ( 0 ).Length; arc.Carry = with; meant = null;
		airSeq = null; falls = true; airTick = 0; Change( 10 ); shows = Shows.Air; node = -1;
	}

	/// <summary>The coil's collision: the 0.48 m CharacterCapsule of radius r (character +0x1040), from her feet; shorter than two radii it is a
	/// ball (how 0x142f17490 builds a capsule that short is not read: INFERRED).</summary>
	static float CoilCapsule( float r ) => MathF.Max( 0.48f * Metre, 2 * r );
}

// ---- Shift: the StartDash node and its dashes (COMBAT_MAP 3; traced and built 2026-12-20) ----
// The dash drivers (DashDriverAsset, runtime ctor 0x142ee0aa0, update 0x142f0aeb0) on the walking driver's collision machinery; the back
// dash's exit (DashCompensationDriverAsset, ctor 0x142ee0700, update 0x142f0a900); the walking driver's stop at a ledge (0x142f1c360 with
// its edge finder 0x142f1c560 and its drop check 0x142f20ff0). A driver's progress is its tag window's share run (state +0x84 / +0x80,
// 0x142cdcc50; the window's length advanced by the tick, 0x142cf84d0); a DriverTag with no length but LinkFlags 128 runs to its sequence's end.
public sealed partial class CatalystFaithMode
{
	enum Dashes { None, Forward, ForwardSpeed, Left, Right, Back, BackExit, Stopped }
	Dashes dashing;
	FaithSequence dashSeq; float dashTick; string dashNode = "-"; string dashNote = "-";
	/// <summary>The dash driver: her velocity when it began (+0x120, m/s), the dash's direction (+0x130), its start yaw (+0x114), the blocked count (+0x140).</summary>
	Vector3 dashV0, dashDir; float dashStartYaw; int dashBlocked; bool dashCollided, dashAtLedge, dashFirst;
	/// <summary>The StartDash node's copies: Character.TrajectoryPosition -> MovementSystemDash.StartPosition, Timestamp.Now -> Dash.StartTime.</summary>
	Vector3 dashStart; float dashStartTime;
	/// <summary>DashCompensationDriver: direction and speed when it began, Dash.Duration then and the dash's mean speed, time since, steering held (+0x134).</summary>
	Vector3 compDir; float compV0, compD0, compAvg, compT; bool compSteer, compCanExit;

	/// <summary>Input.DashEnter: Shift pressed (its MouseButtonsMatch: mask 2, the right button, MatchType 1; COMBAT_MAP 1).</summary>
	bool DashPressed => held.Shift && !heldBefore.Shift;

	static float WrapRad( float a ) { while ( a > MathF.PI ) a -= 2 * MathF.PI; while ( a < -MathF.PI ) a += 2 * MathF.PI; return a; }

	/// <summary>
	/// The StartDash node (Locomotion's transition after Jump and the missed attacks, before the Springboard on JumpHold; ENTRY Input.DashEnter
	/// &amp; Unlock.Shift (taken as unlocked, as her other unlocks) &amp; !Character.ForceWalking): its first transition whose node's entry holds -
	/// UncontrolledSlideStart (not built), DashCombatLeft / Right (an enemy target sideways: combat not built), DashLeftSpeed (IsSprinting
	/// &amp; Input.LeftDashLS), DashLeft, DashRightSpeed, DashRight, DashBack (Input.BackDashLS), DashCombatForward (not built),
	/// DashForwardSpeed (Character.IsSprinting := MovingSpeedXZ &gt; 6), DashForward. On keyboard LeftDashLS / RightDashLS / BackDashLS are
	/// A / D / S held (keys 30 / 32 / 31).
	/// </summary>
	Vector3? BeginDash( Vector3 here, Vector3 ahead, Vector3 right, Vector3 move, float? floor, float dt )
	{
		float flat = new Vector2( velocity.x, velocity.y ).Length; bool sprinting = flat > 6;
		Dashes kind; string node, name;
		if ( move.y > 0.5f ) { kind = Dashes.Left; node = sprinting ? "DashLeftSpeed Node" : "DashLeft Node"; name = "RunDodgeLeft"; }
		else if ( move.y < -0.5f ) { kind = Dashes.Right; node = sprinting ? "DashRightSpeed Node" : "DashRight Node"; name = "RunDodgeRight"; }
		else if ( move.x < -0.5f ) { kind = Dashes.Back; node = "DashBack Node"; name = "TempDashBackSeq"; }
		else if ( sprinting ) { kind = Dashes.ForwardSpeed; node = "DashForwardSpeed Node"; name = "Shift_Loco_Jog_Fwd"; }
		else { kind = Dashes.Forward; node = "DashForward Node"; name = "Shift_Run_Start_FwdSeq"; }
		var q = FaithPoses.Sequence( name ); if ( q is null || DashDriver( kind, q ) is null ) { dashNote = $"no {name}"; return null; }
		dashStart = here; dashStartTime = Time.Now;
		StartDash( kind, node, q, here, ahead, right );
		Stand(); seq = null;
		return DashStep( here, ahead, right, Vector3.Zero, 0, floor, dt, true );
	}

	/// <summary>The dash driver of a dash: its sequence's (the speed run: ShiftRunFwdSeq's, the last of its layers' drivers - see GAPS).</summary>
	static FaithSequence DashDriver( Dashes kind, FaithSequence q ) => kind == Dashes.ForwardSpeed ? (FaithPoses.Sequence( "ShiftRunFwdSeq" ) is { Dash: not null } r ? r : null) : q.Dash is not null ? q : null;

	void StartDash( Dashes kind, string nodeName, FaithSequence q, Vector3 here, Vector3 ahead, Vector3 right )
	{
		dashing = kind; dashNode = nodeName; dashSeq = q; dashTick = 0; dashFirst = true; dashBlocked = 0; dashCollided = false; dashAtLedge = false;
		currentMove = 30; // the dash nodes' IntegerGameStateTag: MovementSystem.CurrentMove 30
		if ( DashDriver( kind, q )?.Dash is { } d )
		{
			// the runtime ctor (0x142ee0aa0): +0x120 her velocity (m/s), +0x130 the trajectory's forward / -side / +side / -forward by Direction
			dashV0 = velocity.WithZ( 0 );
			dashDir = d.Direction switch { 1 => ahead, 2 => -right, 3 => right, 4 => -ahead, _ => Vector3.Zero };
			dashStartYaw = MathF.Atan2( dashDir.y, dashDir.x );
		}
		Change( 10 ); shows = Shows.Dash; node = -1;
		if ( kind == Dashes.ForwardSpeed && FaithPoses.Space( FaithPoses.DashSpaces[0] ) is { } sp )
		{
			var flat = velocity.WithZ( 0 ); var look = Rotation.FromYaw( Controller.EyeAngles.yaw );
			var local = new Vector3( Vector3.Dot( flat, look.Forward ), Vector3.Dot( flat, look.Right ), 0 );
			sigX = Math.Clamp( MathF.Atan2( local.y, local.x ), sp.XMin, sp.XMax ); sigY = Math.Clamp( flat.Length, sp.YMin, sp.YMax ); cycle = 0;
		}
	}

	/// <summary>
	/// One step of a dash node: its transitions (in the node's order, a target's ENTRY holding: Locomotion needs HasFloor), then its driver.
	/// Null: out of the dash into Locomotion or Fall (the walking or the step-off fall below goes on with her velocity).
	/// </summary>
	Vector3? DashStep( Vector3 here, Vector3 ahead, Vector3 right, Vector3 stick, float magnitude, float? floor, float dt, bool first = false )
	{
		if ( dashSeq is null ) { EndDash(); return null; }
		if ( !first ) dashTick += dt * 60;
		float at = MathF.Min( dashTick, dashSeq.Ticks ); bool atEnd = dashTick >= dashSeq.Ticks, has = floor is not null;
		// the driver's sweep result of the last step (0x142f3af70 returns its hit fraction < 1): her collision's slide stopped by something
		// (lastHit; a step climbed does not count). More than 5 in a row (+0x140, down one when free): MovementSystem.Dash.Collided. The
		// compensation driver has no Collided: the state keeps the back dash's last value.
		if ( !first && dashing is not (Dashes.BackExit or Dashes.Stopped) ) { if ( lastHit is not null ) dashBlocked++; else if ( dashBlocked > 0 ) dashBlocked--; dashCollided = dashBlocked > 5; }
		bool early = dashSeq.Open( "EarlyDashOut", at ), earlyOut = dashCollided || dashAtLedge; // Dash.EarlyBranchOut := Collided | IsFullyAligned (false) | StoppedAtLedge
		bool afterFirst = !dashFirst;
		string to = null; // "Loco", "Fall", "Ledge", "Collision", "BackExit"
		switch ( dashing )
		{
			case Dashes.Forward:
				if ( afterFirst && dashCollided ) to = "Collision";
				else if ( early && earlyOut && has ) to = "Loco";
				else if ( early && !has ) to = "Fall";
				else if ( atEnd && has ) to = "Loco";
				else if ( dashSeq.Open( "MoveOut", at ) && has ) to = "Loco";
				else if ( atEnd ) to = "Fall";
				break;
			case Dashes.Left or Dashes.Right:
				if ( afterFirst && dashCollided ) to = "Collision";
				else if ( early && dashAtLedge ) to = "Ledge";
				else if ( early && earlyOut && has ) to = "Loco";
				else if ( early && !has ) to = "Fall";
				else if ( atEnd && has ) to = "Loco"; // in-window MidRunIn
				break;
			case Dashes.Back:
				if ( afterFirst && dashCollided ) to = "Collision";
				else if ( early && dashAtLedge ) to = "Ledge";
				else if ( early && !has ) to = "Fall";
				else if ( dashSeq.Open( "MoveOut", at ) && !held.Shift ) to = "BackExit"; // IF !Input.DashHold
				else if ( atEnd ) to = "BackExit";
				break;
			case Dashes.BackExit:
				if ( afterFirst && dashCollided ) to = "Collision";
				else if ( dashAtLedge ) to = "Ledge";
				else if ( compCanExit && has ) to = "Loco";
				else if ( compCanExit ) to = "Fall";
				break;
			case Dashes.ForwardSpeed:
				// its windows are its master clip's (Shift_Loco_Jog_Fwd); no ledge or early ways out
				if ( afterFirst && dashCollided ) to = "Collision";
				else if ( JumpPressed && has ) to = "Loco"; // into Locomotion IF Input.Jump: its Jump goes on there
				else if ( !has ) to = "Fall";
				else if ( dashSeq.Open( "MoveOut", at ) && !held.Shift ) to = "Loco"; // IF !Input.DashHold
				else if ( dashSeq.Open( "EndBranch", at ) || atEnd ) to = "Loco";
				break;
			case Dashes.Stopped:
				if ( atEnd ) to = has ? "Loco" : "Fall";
				break;
		}
		dashFirst = false;
		if ( to is "Loco" or "Fall" ) { dashNote = $"{dashNode} -> {to} at {at:0}"; EndDash(); return null; }
		if ( to is "Ledge" or "Collision" )
		{
			// DashStoppedAtLedge / DashStoppedAtCollision: ShiftStoppedAtLedge (20 ticks), no driver tag of its own: nothing moves her
			if ( FaithPoses.Sequence( "ShiftStoppedAtLedge" ) is { } stop ) { dashNote = $"{dashNode} -> {to} at {at:0}"; dashing = Dashes.Stopped; dashNode = to == "Ledge" ? "DashStoppedAtLedge Node" : "DashStoppedAtCollision Node"; dashSeq = stop; dashTick = 0; Change( 10 ); }
			else { EndDash(); return null; }
		}
		else if ( to == "BackExit" && FaithPoses.Sequence( "DashBackExitSeq" ) is { } exit && FaithPoses.GameNode( "DashBackExit Node" )?.DashBack is not null )
		{
			// DashCompensationDriver's start (0x142ee0700): her horizontal velocity's direction and speed, Dash.Duration (Timestamp.Now - Dash.StartTime),
			// the dash's mean speed |position - StartPosition| / Duration; its start yaw is the back dash's (a value the dash ctor leaves behind)
			var flat = velocity.WithZ( 0 ); compV0 = flat.Length; compDir = compV0 > 0 ? flat / compV0 : -ahead;
			compD0 = Time.Now - dashStartTime; compAvg = compD0 > 1.52588e-5f ? (here - dashStart).WithZ( 0 ).Length / Metre / compD0 : 0;
			compT = 0; compSteer = false; compCanExit = false;
			dashNote = $"{dashNode} -> BackExit at {at:0}"; dashing = Dashes.BackExit; dashNode = "DashBackExit Node"; dashSeq = exit; dashTick = 0; Change( 10 );
		}
		if ( dashing == Dashes.Stopped ) { velocity = Vector3.Zero; return Vector3.Down * (floor ?? 0) / dt; }

		// the driver
		Vector3 vel; bool stopAtLedge;
		if ( dashing == Dashes.BackExit )
		{
			var c = FaithPoses.GameNode( "DashBackExit Node" ).DashBack.Value; stopAtLedge = true;
			compT += dt; float exitSpeed = compSteer ? c.ExitSpeed : 0;
			compDir = DashTurn( compDir, stick, magnitude, c.AngleSpeed, c.MaxOffset, dashStartYaw, dt );
			float target = (compD0 + compT) * 7.2f, ct = c.Time, cs = c.Speed;
			float tc = MathF.Min( compT, ct ), v = ct > 0 ? (cs - compV0) / ct * tc + compV0 : cs;
			float dist = (compV0 - v) * tc * 0.5f + compD0 * compAvg + tc * v, speed;
			if ( compT <= ct ) { compSteer = magnitude > 0.3f; speed = v; }
			else
			{
				float t2 = ((ct + compD0) * 7.2f - dist) / (((exitSpeed - cs) * 0.5f + cs) - 7.2f);
				float t = MathF.Min( t2, compT - ct ); dist = cs * t + dist + t * 0.5f * (exitSpeed - cs);
				speed = t2 > 1e-6f ? (exitSpeed - cs) * (t / t2) + cs : exitSpeed;
			}
			compCanExit = dist <= target; // MovementSystem.Dash.CanExit
			vel = compDir * speed;
		}
		else
		{
			var dq = DashDriver( dashing, dashSeq ); var d = dq.Dash.Value; stopAtLedge = d.StopAtLedge;
			float dtick = dashing == Dashes.ForwardSpeed ? MathF.Min( dashTick, dq.Ticks ) : at;
			float p = d.To > d.From ? Math.Clamp( (dtick - d.From) / (d.To - d.From), 0, 1 ) : 1;
			dashDir = DashTurn( dashDir, stick, magnitude, d.AngleSpeed, d.MaxOffset, dashStartYaw, dt );
			// from the way she was going (faster than 2 m/s, within 90 degrees) into the dash's direction by the progress
			var dir = dashDir; float s0 = dashV0.Length;
			if ( s0 > 2 && Vector3.Dot( dashV0, dashDir ) > 0 )
			{
				var n0 = dashV0 / s0; float cos = Math.Clamp( Vector3.Dot( n0, dashDir ), -1, 1 );
				if ( cos <= 0.996195f ) { float th = MathF.Acos( cos ), sn = MathF.Sin( th ); dir = (n0 * MathF.Sin( (1 - p) * th ) + dashDir * MathF.Sin( p * th )) / sn; }
				else dir = Vector3.Lerp( n0, dashDir, p ).Normal;
			}
			float speed = d.Start + (d.End - d.Start) * p;
			vel = dir * speed;
		}
		var mv = vel * Metre * dt;
		if ( stopAtLedge ) { mv = LedgeStop( here, mv, out bool stopped ); dashAtLedge = stopped; } else dashAtLedge = false;
		velocity = (mv / dt / Metre).WithZ( 0 );
		return mv / dt + Vector3.Down * (floor ?? 0) / dt;
	}

	/// <summary>
	/// The dash direction's turn (0x142eea570): with the stick past 0.3, toward it by at most AngleSpeed (deg/s) this step, and never more than
	/// MaximumAngleOffset from the start yaw.
	/// </summary>
	static Vector3 DashTurn( Vector3 dir, Vector3 stick, float magnitude, float angleSpeed, float maxOffset, float startYaw, float dt )
	{
		if ( magnitude <= 0.3f || stick.WithZ( 0 ).Length < 1e-5f ) return dir;
		float cur = MathF.Atan2( dir.y, dir.x ), want = MathF.Atan2( stick.y, stick.x ), step = angleSpeed * MathF.PI / 180 * dt, most = maxOffset * MathF.PI / 180;
		float d = Math.Clamp( WrapRad( want - cur ), -step, step );
		float off = Math.Clamp( WrapRad( d + cur - startYaw ), -most, most );
		float yaw = off + startYaw; return new Vector3( MathF.Cos( yaw ), MathF.Sin( yaw ), 0 );
	}

	void EndDash()
	{
		dashing = Dashes.None; dashSeq = null; dashTick = 0;
		if ( shows == Shows.Dash ) { Change( 10 ); shows = Shows.Stand; node = -1; }
	}

	/// <summary>
	/// The walking driver's stop at a ledge (0x142f1c360), metres inside: the edge along the move (0x142f1c560) and, if one is found, the drop
	/// beyond it (0x142f20ff0); a real drop stops the move where her middle is StopAtLedgeRadius (0.3) from the edge's face, the rest of the move
	/// slid along the edge and stopped by a second edge if there is one. Returns the move (s&amp;box units).
	/// </summary>
	Vector3 LedgeStop( Vector3 here, Vector3 move, out bool stopped )
	{
		const float radius = 0.3f, trace = 1f; stopped = false;
		var pos = here / Metre; var m = move / Metre;
		if ( !LedgeEdge( pos, m, radius, out float t, out var edge, out var n ) || !LedgeDrop( pos, m, edge, n, trace ) ) return move;
		stopped = true;
		var done = m * t; var rest = m * (1 - t); rest -= n * Vector3.Dot( n, rest );
		var final = LedgeEdge( pos + done, rest, radius, out float t2, out _, out _ ) ? rest * t2 + done : rest + done;
		return final * Metre;
	}

	SceneTrace LedgeTrace( Vector3 a, Vector3 b, float r = 0 ) => (r > 0 ? Scene.Trace.Sphere( r * Metre, a * Metre, b * Metre ) : Scene.Trace.Ray( a * Metre, b * Metre )).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" );

	/// <summary>
	/// 0x142f1c560: the move's way d and length; a 0.2 m ball from 0.4 m up along it: something in the way, no edge (her collision has it).
	/// Else three points P = here + d (len + r), then each of P + d r, P + side r, P - side r: a ray down 1.2 m from 0.2 m up finding nothing
	/// is a drop there, and a ray from 0.1 m under her floor back toward her finds the edge's face (normal under 45 deg from level); the move's
	/// share t at which her middle comes within r of that face, the smallest of the three.
	/// </summary>
	bool LedgeEdge( Vector3 pos, Vector3 move, float r, out float t, out Vector3 edge, out Vector3 n )
	{
		t = 1; edge = default; n = default;
		var flat = move.WithZ( 0 ); float len = flat.Length; if ( len < 1.19209e-7f ) return false;
		var d = flat / len; var side = new Vector3( d.y, -d.x, 0 );
		if ( LedgeTrace( pos + Vector3.Up * 0.4f, pos + Vector3.Up * 0.4f + d * len, 0.2f ).Run().Hit ) return false;
		var p0 = pos + d * (len + r); bool found = false;
		for ( int i = 0; i < 3; i++ )
		{
			var q = p0 + (i == 0 ? d * r : i == 1 ? side * r : -side * r);
			if ( LedgeTrace( q + Vector3.Up * 0.2f, q + Vector3.Up * 0.2f + Vector3.Down * 1.2f ).Run().Hit ) continue;
			var back = (pos - q).WithZ( 0 ); float bl = back.Length; if ( bl < 1e-6f ) continue;
			var from = q + Vector3.Down * 0.1f; var tr = LedgeTrace( from, from + back ).Run();
			if ( !tr.Hit || tr.Normal.z >= 0.707f ) continue;
			var hn = (-tr.Normal).WithZ( 0 ); if ( hn.LengthSquared <= 1.19209e-7f ) continue; var nn = hn.Normal;
			var hit = tr.HitPosition / Metre; float d0 = Vector3.Dot( pos - hit, nn ), d1 = Vector3.Dot( pos + move - hit, nn ), tt;
			if ( MathF.Abs( d0 ) > r ) { if ( d0 <= r || r <= d1 ) continue; tt = (d0 - r) / (d0 - d1); } else tt = 0;
			if ( !found || tt < t ) { t = tt; edge = hit; n = nn; found = true; }
		}
		return found;
	}

	/// <summary>
	/// 0x142f20ff0: only if her move (10 m on) crosses the line 0.32 m beyond the edge; from that crossing, at her height, her falling arc with
	/// her velocity (gravity 19.64, falling at most 20 m/s) in thirds of a second for a second, a 0.3 m ball between the points: meeting nothing,
	/// or meeting it more than StopAtLedgeTraceDistance (1 m) below her, is a drop to stop at; a lower floor within that is not.
	/// </summary>
	bool LedgeDrop( Vector3 pos, Vector3 move, Vector3 edge, Vector3 n, float trace )
	{
		var flat = move.WithZ( 0 ); if ( flat.LengthSquared < 1.19209e-7f ) return false;
		var a0 = new Vector2( pos.x, pos.y ); var a1 = a0 + new Vector2( flat.x, flat.y ).Normal * 10;
		var c = edge - n * 0.32f; var along = new Vector3( n.y, -n.x, 0 ) * 10;
		var b0 = new Vector2( c.x - along.x, c.y - along.y ); var b1 = new Vector2( c.x + along.x, c.y + along.y );
		var r = a1 - a0; var s = b1 - b0; float den = r.x * s.y - r.y * s.x; if ( MathF.Abs( den ) < 1e-9f ) return false;
		var w = b0 - a0; float ta = (w.x * s.y - w.y * s.x) / den, tb = (w.x * r.y - w.y * r.x) / den;
		if ( ta < 0 || ta > 1 || tb < 0 || tb > 1 ) return false;
		var cross = a0 + r * ta; var start = new Vector3( cross.x, cross.y, pos.z );
		var v = velocity; var vh = v.WithZ( 0 ); float hs = vh.Length; var vd = hs > 1e-6f ? vh / hs : Vector3.Zero; float vy = v.z;
		float tTerm = (vy + 20) / 19.64f;
		Vector3 At( float time ) { float tc = MathF.Min( time, MathF.Max( tTerm, 0 ) ), tl = MathF.Max( time - tc, 0 ); return start + vd * hs * time + Vector3.Up * (vy * tc - 9.82f * tc * tc - 20 * tl); }
		var prev = start;
		for ( int i = 1; i <= 3; i++ )
		{
			var next = At( i / 3f ); var tr = LedgeTrace( prev, next, 0.3f ).Run();
			if ( tr.Hit ) return pos.z - tr.HitPosition.z / Metre > trace;
			prev = next;
		}
		return true;
	}
}

// ---- the quick turn (Q): Faith.ArmsAndHands' StartQuickTurn -> Turn180 Node, its Pamplona LookAt Tag (COMBAT_MAP 3c/3d; traced and tested 2026-12-20) ----
public sealed partial class CatalystFaithMode
{
	bool quickTurn; FaithSequence qtSeq; float qtTick; string qtNote = "-";
	/// <summary>The PamplonaFeature's look-at state (character +0xee0; set up by 0x142f3ebf0, applied by 0x142f3cd40): start yaw and pitch,
	/// target yaw (degrees, s&amp;box's: left positive, as Character.LookYawLeft is positive), elapsed and duration (seconds), on.</summary>
	float laStartYaw, laStartPitch, laTargetYaw, laElapsed, laDuration; bool laActive;
	/// <summary>The look-at's LerpType (0x142b69780: 0 a quarter cosine, 3 linear - the hang quick turn's).</summary>
	int laLerp;
	/// <summary>Input.Turn180: Q pressed (Input.Turn180 Mouse Button Matcher1: mask 4, the MouseMiddle concept on Q; MatchType 1).</summary>
	bool TurnPressed => held.Turn && !heldBefore.Turn;

	/// <summary>
	/// In the movement step. Faith.ArmsAndHands runs while its layer is on (FaithArmsAndHandsBool: MovementSystem.CurrentMove Default, StandIdle,
	/// Walk, Jump, MagropeSwing or MagropePullDown); from its Transparent Start, StartQuickTurn's entry: Input.Turn180 &amp; MovementSystem.HasFloor
	/// &amp; !Disarm.HasAttackTarget &amp; no Sentinel beatdown (combat not built: no target, no beatdown) -> Turn180 Node (Turn90 Left / Right are
	/// Constant.False). Its sequence (QuickTurnChooser by Character.LastDeltaYawWasClockwise; both have MoveOut at 32) runs until its MoveOut
	/// window, the node's way back to Transparent Start. Its arms clip (the layer's mask FaithArmsAndHandsChooser) is not shown: see GAPS.
	/// </summary>
	void QuickTurnStep( float? floor, float dt )
	{
		if ( quickTurn )
		{
			qtTick += dt * 60;
			if ( qtSeq is null || qtSeq.Open( "MoveOut", qtTick ) || qtTick >= qtSeq.Ticks ) { quickTurn = false; qtNote += $" | out at {qtTick:0}"; }
			return;
		}
		if ( !TurnPressed || floor is null || airborne || currentMove is not (0 or 1 or 2 or 10 or 15 or 25) ) return;
		if ( FaithPoses.GameNode( "Turn180 Node" )?.LookAt is not { Mode: 1 } la ) { qtNote = "no look-at tag"; return; }
		qtSeq = FaithPoses.Sequence( "StandRunTurn180LeftSeq" ); qtTick = 0; quickTurn = true;
		// the tag's start (0x142f3ebf0): the look's yaw and pitch now; the target yaw = now + Angle, by the shortest way (0x142ef8c60): a turn
		// of exactly half a circle goes the negative way (the look-at state's first byte, 1 from its constructor 0x142ee3520 and written by nothing
		// else found) - clockwise, since Character.LookYawLeft is a positive relative yaw; duration = TicksToReachTarget / 60 s
		var a = Controller.EyeAngles; laStartYaw = a.yaw; laStartPitch = a.pitch; laElapsed = 0; laDuration = la.Ticks / 60f; laActive = true; laLerp = la.Lerp;
		float d = WrapDeg( la.Angle ); if ( la.ShortestPath && MathF.Abs( MathF.Abs( d ) - 180 ) < 1.52588e-05f * 180 / MathF.PI ) d = -MathF.Abs( d );
		laTargetYaw = laStartYaw + d;
		qtNote = $"turn from {laStartYaw:0} to {laTargetYaw:0}, pitch {laStartPitch:0} -> 0 over {la.Ticks} ticks (lerp {la.Lerp})";
	}

	static float WrapDeg( float d ) { while ( d > 180 ) d -= 360; while ( d <= -180 ) d += 360; return d; }

	/// <summary>
	/// Each frame (0x142f3cd40, mode 1): the look laid to start + (target - start) w in yaw and pitch start + (0 - start) w (mode 1 looks level),
	/// w = the lerp curve at 1 - elapsed / duration (0x142b69780; LerpType 0: a quarter cosine sampled at 21 points, cos(u 90 deg), 0 at u = 1);
	/// the player's look input is not used meanwhile. Elapsed grows while the tag is on; with the tag gone and the time run, the look is the
	/// player's again (0x142f3ebf0 clears the mode).
	/// </summary>
	void QuickTurnLook( float dt )
	{
		if ( !laActive || Controller is null ) return;
		laElapsed += dt;
		// the weight 0x142b69780(LerpType, u = clamp(1 - elapsed / duration)): type 0 the cosine table, type 3 1 - u (COMBAT_MAP 3d)
		float s = laDuration > 0 ? laElapsed / laDuration : 1, w = laLerp == 3 ? Math.Clamp( s, 0, 1 ) : LerpCurve0( Math.Clamp( 1 - s, 0, 1 ) );
		var a = Controller.EyeAngles; a.yaw = laStartYaw + (laTargetYaw - laStartYaw) * w; a.pitch = laStartPitch * (1 - w); Controller.EyeAngles = a;
		if ( !quickTurn && !hangQt && laElapsed >= laDuration ) laActive = false; // the tag is gone (the ground turn's node, the hang's quick-turn node) and the time run
	}

	/// <summary>LerpType 0 (0x142b69780 with its table at 0x1420f4190): cos(i * 4.5 deg) at i = 0..20, linear between them, 0 from u = 1.</summary>
	static float LerpCurve0( float u )
	{
		int i = (int)(u * 20); if ( i >= 20 ) return 0;
		float f = Math.Clamp( u * 20 - i, 0, 1 );
		return (1 - f) * MathF.Cos( i * MathF.PI / 40 ) + f * MathF.Cos( (i + 1) * MathF.PI / 40 );
	}
}
