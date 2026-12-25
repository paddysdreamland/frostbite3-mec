using System.Collections.Generic;
using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith hanging from a ledge: the Hang node (grab, hang, heave up, drop), from the game's code and data (traced 2026-12-20; FAITH_MAP 2f
// "HANG data"): MovementSystem.CanHang (the ledge top within 30 deg of flat) and AllowedHangDistance (kernel a0350800), IntoHangDatabase,
// the IntoLedgeAlign driver (0x142f0daf0: the Connect joint moved and turned onto the ledge over the driver's window, its weight rising
// evenly, 0x142f3d7c0), HangHeaveUpDatabase and the heave's VaultDriverAsset (the vault placement), HangDropChooser.
// The look on the ledge (traced 2026-12-20): ClimbSystem.HangYawDegreesFloat = degrees(wrap 0..2pi(pi + yaw(edge normal) - LookYaw)) (kernel
// a0350800; 0..180 = right of the wall's direction: HangDirectionRight). The Hang expression kernel 9b6a0800 makes of it the idle's phases
// (HangIdleRightFloat = yaw / 225, HangIdleLeftFloat = (360 - yaw) / 225; past 1: 1 when it was looking back, else 0), the side switches
// (right to left past 225, left to right under 135), HangDirectionBack (90..270), HangDirectionForward (over 315 or under 45) and
// AllowHangClimbLeftRight (over 250 or under 120). Hang.QuickTurn.IsLeft is a tag of the HangIdleLeft node (reset on leaving it).
// The climbing analysis (ClimbSystem.Obstacle.*: heave up, climbing between ledges, the drop's CanHang) is CatalystFaith.Climb.cs.
// Stand-ins (GAPS.md): the side switch blends its clips by the look along its line (linear between neighbours, the 1-D Voronoi read as such; its pitch blend is not built); the
// idle's look-up/down blend (Character.AimPitch.SpringFloat) is not built; no quick turn and no shimmying yet.
public sealed partial class CatalystFaithMode
{
	enum Hangs { None, Into, Idle, Climb, ClimbStart, ClimbUp, ClimbDown, ClimbStop, CornerIn, CornerOut, PastObstacle }
	Hangs hang; FaithSequence hangSeq; float hangTick, hangYaw, hangYaw0; Vector3 hangL, hangN, hangJ0; Behind hangBehind; string hangNote = "-";
	bool hangLeft, hangBack, hangSwitching; float hangPhase; Vector3 hangRest;
	/// <summary>Hang.QuickTurn (kernel a0350800 and the HangIdle*QuickTurn nodes, read 2026-12-21): CanEnter.Timer (0.9 s from a Q press, counting
	/// down every update; CatalystFaith.Mode.cs), IsActive (in a quick-turn node), CanExit.Timer (the time in it: out past 0.3 s).</summary>
	float hangQtEnter; bool hangQt; float hangQtTime;

	/// <summary>
	/// ClimbSystem.HangYawDegreesFloat = degrees(wrap 0..2pi(pi + yaw(edge normal) - LookYaw)) (kernel a0350800): the wall's direction less
	/// where she looks, yaw growing to the left (s&box's sense), so it grows as she looks to her RIGHT: HangDirectionRight (0..180) = looking
	/// right, HangIdleRight, whose clip keeps the LEFT hand on the ledge and turns her right around it (its Connect yaw -90 -> +135); its tags
	/// keep the left hand's IK on throughout and the right one's only for ticks 0..16. (2026-12-20: the sign had been flipped to answer
	/// mirrored reaches seen while the idle held her root still; with Connect kept on the ledge the game's sign is back.)
	/// </summary>
	float HangLook() { float d = (YawOf( -hangN ) - Controller.EyeAngles.yaw) % 360; return d < 0 ? d + 360 : d; }
	float hangLookNow;

	/// <summary>The hang idle's tick as shown: the look phase of its side (the HangIdle blend spaces' master, MasterLength 100) or its own clock.</summary>
	float HangShownTick() => hang == Hangs.Idle && !hangSwitching ? hangPhase * hangSeq.Ticks : Shown( hangTick );

	/// <summary>MovementSystem.HasLedge: the analysis found a ledge (Ledge, VaultLedge; the corner kinds are not found here).</summary>
	bool HasLedge => obstacle.Type is ObstacleLedge or 6;

	/// <summary>
	/// The Hang node's entry: CanHang (the top within 30 deg of flat), AllowedHangDistance (the ledge under 1 m away, 2 m if she moves more
	/// than 100 deg off her facing, and higher than 0.56 m over her feet), not from more than 10 m up; and the ways in: HasLedge, Ctrl not held.
	/// </summary>
	bool HangEntry( Vector3 here, Vector3 v )
	{
		if ( !HasLedge || held.Duck || !behind.CanHang ) return false;
		var flat = v.WithZ( 0 ); var facing = Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward;
		float off = flat.Length > 1e-3f ? MathF.Acos( Math.Clamp( Vector3.Dot( flat.Normal, facing ), -1, 1 ) ) * 180 / MathF.PI : 0;
		bool distance = behind.Distance < (off <= 100 ? 1 : 2) && behind.Height > 0.56f;
		return distance && (jumpStartZ - here.z) / Metre <= 10;
	}

	/// <summary>
	/// Into the hang: IntoHangDatabase's row by the ledge's height and drop behind, the move she came from (CurrentMove: 2 Jump, else Fall - the
	/// Fall node's value is not read), her velocity's pitch (MovementSystem.Hang.Entry.Pitch), the time since the jump and its distances.
	/// </summary>
	bool BeginHang( Vector3 here, Vector3 v, bool fromJump )
	{
		// IntoHangChooser: IntoHangFreeChooser (MovementSystem.IntoHangFreeDatabase) when MovementSystem.HangFree, else IntoHangChooser
		var t = FaithPoses.Table( moveHangFree ? "MovementSystem.IntoHangFreeDatabase" : "MovementSystem.IntoHangDatabase" ); if ( t is null ) return false;
		float pitch = MathF.Atan2( v.z, MathF.Max( 1e-4f, new Vector2( v.x, v.y ).Length ) ) * 180 / MathF.PI;
		var b = behind; float sinceJump = currentMove == 2 ? airTick / 60 : 0; // FaithJumpTime counts while CurrentMove is Jump
		var face = Rotation.FromYaw( Controller.EyeAngles.yaw ); var flatV = v.WithZ( 0 );
		float movingAngle = flatV.Length > 1e-3f ? MathF.Atan2( Vector3.Dot( flatV, face.Right ), Vector3.Dot( flatV, face.Forward ) ) : 0;
		string pick = t.PickGame( n => n switch
		{
			"MovementSystem.LedgeDistance" => b.Distance, "Character.FallingSpeed" => v.z, "Character.MovingAngle" => movingAngle,
			"MovementSystem.LedgeHeight" => b.Height, "MovementSystem.Obstable.BehindHeight" => b.BehindHeight, "MovementSystem.CurrentMove" => currentMove,
			"MovementSystem.Obstacle.Type" => obstacle.Type, "MovementSystem.Hang.Entry.Pitch" => pitch, "FaithJumpTime" => sinceJump,
			"JumpDistanceXZ" => new Vector2( here.x - jumpStart.x, here.y - jumpStart.y ).Length / Metre, "JumpDistanceY" => (here.z - jumpStart.z) / Metre, _ => 0,
		} );
		if ( FaithPoses.Sequence( pick ) is not { } q ) { hangNote = $"no row ({pick ?? "none"})"; return false; }
		hang = Hangs.Into; hangSeq = q; hangTick = 0; hangBehind = b; hangSwitching = false; hangBack = false; hangPhase = 0;
		hangFree = moveHangFree; hangFreeFloat = hangFree ? 1 : 0;
		LayerHolds( Holding.Ledge, obstacle.Thing, obstacle.Shape );
		hangL = b.Top; hangN = obstacle.Normal.WithZ( 0 ).Normal; hangYaw0 = Controller.EyeAngles.yaw; hangYaw = YawOf( -hangN );
		hangJ0 = here + Rotation.FromYaw( hangYaw0 ) * ConnectModel( q, 0 );
		arc = null; meant = null; airSeq = null; falls = false; landPrepare = 0; airborne = true; wall = null; vault = null;
		Change( 10 ); shows = Shows.Hang; node = -1; hangNote = q.Name;
		return true;
	}

	/// <summary>Her yaw on the ledge while the grab's align weight rises (0 at the grab, 1 at the end of its window).</summary>
	float HangYawNow( float w ) => hangYaw0 + Wrap( hangYaw - hangYaw0 ) * w;

	/// <summary>
	/// A hang tick. Into: the IntoLedgeAlign driver's window moves Connect from where it was onto the ledge and turns her to face the wall,
	/// evenly; after it Connect stays on the ledge; at the sequence's end the hang idle. Idle: Connect on the ledge. Ways out (the Hang node):
	/// heave up (Space or W, when the ledge allows it: a vault ledge she can heave onto), drop (Ctrl, or S with a safe landing below).
	/// </summary>
	Vector3 HangStep( Vector3 here, float dt )
	{
		hangTick += dt * 60; if ( hang != Hangs.Idle ) hangQt = false;
		var q = hangSeq; float w = 1;
		if ( hang == Hangs.Into && q.Drivers.FirstOrDefault( d => d.What.StartsWith( "IntoLedgeAlignDriverAsset" ) ) is { } win && win.To > win.From )
			w = Math.Clamp( (hangTick - win.From) / (win.To - win.From), 0, 1 );
		float yaw = HangYawNow( w ); var r = Rotation.FromYaw( yaw );
		var target = hangJ0 + (hangL - hangJ0) * w;
		// the Hang expression (kernel 9b6a0800) on the look against the wall
		float look = HangLook(); hangLookNow = look;
		bool lookBack = look > 90 && look < 270, lookForward = look > 315 || look < 45;
		bool rightToLeft = look / 225 > 1, leftToRight = (360 - look) / 225 > 1;
		float rightPhase = rightToLeft ? (hangBack ? 1 : 0) : look / 225, leftPhase = leftToRight ? (hangBack ? 1 : 0) : (360 - look) / 225;
		hangBack = lookBack; // HangDirectionBack as the next update reads it
		if ( hang == Hangs.Into && hangTick >= q.Ticks )
		{
			// the HangIdle flow's start: HangIdleRight when HangDirectionRight (0..180), else HangIdleLeft
			hangLeft = !(look > 0 && look < 180); hangSwitching = false;
			var idle = FaithPoses.Sequence( hangLeft ? "HangIdleLeftSeq" : "HangIdleRightSeq" );
			if ( idle is not null ) { hang = Hangs.Idle; hangSeq = idle; hangTick = 0; Change( 10 ); hangNote = idle.Name; q = idle; hangRest = here; }
		}
		else if ( hang == Hangs.Idle )
		{
			if ( hangSwitching && hangTick >= q.Ticks )
			{
				// the switch's EndBranch: the idle of the other side
				hangSwitching = false; var idle = FaithPoses.Sequence( hangLeft ? "HangIdleLeftSeq" : "HangIdleRightSeq" );
				if ( idle is not null ) { hangSeq = idle; hangTick = 0; Change( 10 ); hangNote = idle.Name; q = idle; }
			}
			else if ( !hangSwitching && !hangQt && (hangLeft ? leftToRight : rightToLeft) ) // the quick-turn nodes have no switch
			{
				// HangSwitchRightToLeft (HangFromRighttoLeftBool & !HangDirectionForward) and back: the switch's master clip, then the other side
				// looking forward (HangDirectionForward) the node's next way, HangIdleLeft / Right IF HangFrom*Bool: the other idle without the switch
				// (TimeScaleBlend) - the switch plays only when she is not looking at the wall (user 2026-12-21: switches seen while looking straight at it)
				var sw = lookForward ? null : FaithPoses.Sequence( hangLeft ? "HangIdleSwitchHandsLeftToRightSeq" : "HangIdleSwitchHandsRightToLeftSeq" );
				hangLeft = !hangLeft;
				if ( sw is not null ) { hangSwitching = true; hangSeq = sw; hangTick = 0; Change( 10 ); hangNote = sw.Name; q = sw; }
				else if ( FaithPoses.Sequence( hangLeft ? "HangIdleLeftSeq" : "HangIdleRightSeq" ) is { } idle ) { hangSeq = idle; hangTick = 0; Change( 10 ); q = idle; }
			}
			hangPhase = Math.Clamp( hangLeft ? leftPhase : rightPhase, 0, 1 );
			// HangIdleRight / Left into their QuickTurn node after their first update (ENTRY Hang.QuickTurn.CanEnter); back when CanExit (0.3 s in it)
			if ( hangQt ) { hangQtTime += dt; if ( hangQtTime > 0.3f ) { hangQt = false; hangNote = q.Name; } }
			else if ( !hangSwitching && hangTick > 0 && hangQtEnter > 0 ) BeginHangQuickTurn( look );
		}
		bool forward = held.Move.x > 0.5f, back = held.Move.x < -0.5f;
		// the climbing analysis from the ledge (ClimbSystem.Obstacle.*; the climbs run their own from where Connect is going)
		bool climbing = hang is Hangs.ClimbStart or Hangs.ClimbUp or Hangs.ClimbDown or Hangs.ClimbStop;
		bool cornering = hang is Hangs.CornerIn or Hangs.CornerOut or Hangs.PastObstacle;
		if ( !climbing && !cornering ) ClimbAnalysis( hangL, hangN, here );
		// HangFreeFloat (kernel 9b6a0800) toward HangFree in half a second; HangFree: the grab's, then the ledge each climb or corner reaches
		hangFreeFloat = Math.Clamp( hangFreeFloat + (hangFree ? 1 : -1) * dt / 0.5f, 0, 1 );
		bool inWindow = hang == Hangs.Idle || q.Open( "HeaveUp", hangTick ) || q.Open( "VaultOut", hangTick );
		// the Hang node's ways out, in its order: heave up (HangHeaveUp's entry: ClimbSystem.IsAllowedToHeaveUp & HangDirectionForward), the jump
		// off (Input.Jump & !HangDirectionForward, after the first update; no quick turn here), drop (Ctrl; S with a safe landing under 4 m and no
		// ledge to climb down to: !ClimbSystem.CanHang)
		if ( inWindow && (JumpPressed || forward) && lookForward && IsAllowedToHeaveUp ) { hangBehind = climb.Behind; return HeaveUp( here, dt ); }
		// a pipe ahead (the node's fourth way, any time; Query.FindHangSplineForward: CatalystFaith.Rails.cs)
		if ( RailAhead( here, Vector3.Zero, "hang", ladders: false, hangQuery: true ) is { } onPipe ) return onPipe;
		// (the jump off, the drops, the climbs, corners and shimmies: all with !Hang.QuickTurn.IsActive; the heave up without)
		// Space with a bar ahead of her look (not a mere beam): onto it (CatalystFaith.Bars.cs)
		if ( JumpPressed && !held.Duck && IntoBar( here, Vector3.Zero, dt, "hang", true, false, hanging: true, hangs: true ) is { } onBar ) return onBar;
		if ( JumpPressed && !lookForward && hangTick > 0 && !hangQt ) return HangJump( here, dt, lookBack );
		if ( inWindow && !hangQt && (DuckPressed || (back && !climb.CanHang && FloorBelow( here ) < 4)) ) return Drop( here, dt );
		// a ladder ahead (the node's last way, any time)
		if ( RailAhead( here, Vector3.Zero, "hang", pipes: false, hangQuery: true ) is { } onLadder ) return onLadder;
		// Hangidle's climbs: HangClimbUp on Jump, HangClimbDown (stick back, no floor within 0.32 m), HangClimbUpStart (stick forward); entries:
		// IsClimbableLedge & !HangDirectionBack (& !IsAllowedToHeaveUp up)
		if ( hang == Hangs.Idle && !hangSwitching && !hangQt && IsClimbableLedge && !lookBack )
		{
			if ( JumpPressed && !IsAllowedToHeaveUp && BeginClimb( false ) ) climbing = true;
			else if ( back && FloorBelow( here ) >= 0.32f && BeginClimb( true ) ) climbing = true;
			else if ( forward && !IsAllowedToHeaveUp && BeginClimbStart() ) climbing = true;
		}
		bool sideLeft = held.Move.y > 0.5f, sideRight = held.Move.y < -0.5f, allowSide0 = look > 250 || look < 120;
		// round a corner / past a gap: from the climb along the ledge (after its first update) and the corners from the idle too
		// (HangCornerInside*, HangCornerOutside*Slow; ENTRY stick & the corner kind & AllowHangClimbLeftRight; HangClimbPastObstacle*: stick &
		// IsClimbableLedge & IsBlocked & !HangDirectionBack)
		if ( !climbing && !cornering && !hangQt && (sideLeft || sideRight) && ((hang == Hangs.Climb && hangTick > 0 && sideLeft == shimmyLeft) || (hang == Hangs.Idle && !hangSwitching)) )
		{
			if ( (climb.Type is 9 or 8) && allowSide0 && BeginCorner( sideLeft, hang == Hangs.Climb && shimmyFast ) ) cornering = true;
			else if ( hang == Hangs.Climb && IsClimbableLedge && shimmyBlocked && !lookBack && BeginCorner( sideLeft, shimmyFast ) ) cornering = true;
		}
		if ( cornering )
		{
			var placed = CornerStep( here, dt, out float cornerYaw, sideLeft, sideRight );
			hangYawShown = hang is Hangs.Idle ? YawOf( -hangN ) : hang == Hangs.Climb ? YawOf( -hangN ) : cornerYaw; velocity = Vector3.Zero; WorldPosition = placed; return Vector3.Zero;
		}
		if ( climbing )
		{
			var placed = ClimbStep( here, dt, out float climbYaw );
			if ( hang == Hangs.Idle ) { hangYawShown = YawOf( -hangN ); velocity = Vector3.Zero; WorldPosition = placed; return Vector3.Zero; }
			hangYawShown = climbYaw; velocity = Vector3.Zero; WorldPosition = placed; return Vector3.Zero;
		}
		// HangClimbLeft / Right (Hangidle's transitions; ENTRY stick left / right & AllowHangClimbLeftRight: over 250 or under 120); the fast ones
		// while Input.IsSprinting (on the keyboard: Shift not held)
		bool allowSide = look > 250 || look < 120, stickLeft = held.Move.y > 0.5f, stickRight = held.Move.y < -0.5f;
		if ( hang == Hangs.Idle && !hangSwitching && !hangQt && allowSide && (stickLeft || stickRight) && BeginShimmy( stickLeft ) ) q = hangSeq;
		Vector3 to;
		if ( hang == Hangs.Climb ) { to = ShimmyStep( here, dt, allowSide, stickLeft, stickRight ); q = hangSeq; yaw = hangYawShown; }
		// Into: Connect on the ledge as the shown pose has it (IntoLedgeAlign). The idle and its switches: Connect stays on the ledge too -
		// their clips keep her body still and turn the ledge (Connect) and the hand she hangs by around her with the look phase (Connect yaw -90
		// -> +135 over HangClimbIdleRight_Full), so she is placed and turned each frame to keep Connect where the ledge is (its turn at the
		// idle's first frame = facing the wall); without it the hand she hangs by swung 75..92 cm and the turn looked mirrored (user
		// 2026-12-20). INFERRED: the game's mechanism (its trajectory motion or an align driver) is not traced; this keeps the clip's ledge
		// fixed as the clips' own Connect says.
		else if ( hang == Hangs.Idle )
		{
			float shownTick = HangShownTick(); var ct = ConnectModelT( q, shownTick );
			var first = FaithPoses.Sequence( "HangIdleRightSeq" ) is { } idle0 ? ConnectModelT( idle0, 0 ).Rotation : ct.Rotation;
			// the idle's main layer as shown (the look up / down clips, or the free hang's poses): Connect where they have it
			if ( !hangSwitching && HangIdleClips() is { Length: > 0 } items ) { ct = ClipsConnect( items ); if ( hangFree && HangIdleClips( 0, 0 ) is { Length: > 0 } atRest ) first = ClipsConnect( atRest ).Rotation; }
			var ledge = Rotation.FromYaw( YawOf( -hangN ) ) * first;
			var body = ledge * ct.Rotation.Inverse; yaw = BlendedYaw( body.Angles().yaw );
			to = hangL - Rotation.FromYaw( yaw ) * Blended( ct.Position );
		}
		else { yaw = BlendedYaw( yaw ); to = target - Rotation.FromYaw( yaw ) * Blended( ConnectModel( q, Math.Min( hangTick, q.Ticks ) ) ); }
		hangYawShown = yaw; velocity = Vector3.Zero; WorldPosition = to; return Vector3.Zero;
	}
	float hangYawShown;
	
	/// <summary>
	/// HangIdleRightQuickTurn / HangIdleLeftQuickTurn (read 2026-12-21): the same idle table plays on; the node's tags: CanEnter.Timer := 0,
	/// Hang.QuickTurn.IsActive (the left one also IsLeft), and its Pamplona LookAt Tag (mode 1, AngleGS Hang.QuickTurn.TargetAngle, 15 ticks,
	/// LerpType 3, UseShortestPath 0): the look turns by the target angle, taken once when the tag starts (0x142f3ebf0: without the shortest
	/// path the target is the look + the angle as it is), its pitch to level; meanwhile the look input is not used (QuickTurnLook).
	/// </summary>
	void BeginHangQuickTurn( float look )
	{
		if ( FaithPoses.GameNode( hangLeft ? "HangIdleLeftQuickTurn Node" : "HangIdleRightQuickTurn Node" )?.LookAt is not { } t ) { hangNote = "no quick-turn look-at"; hangQtEnter = 0; return; }
		float turn = HangTurnTarget( look, hangLeft );
		var a = Controller.EyeAngles; laStartYaw = a.yaw; laStartPitch = a.pitch; laElapsed = 0; laDuration = t.Ticks / 60f; laLerp = t.Lerp; laActive = true;
		laTargetYaw = laStartYaw + (t.ShortestPath ? WrapDeg( turn ) : turn);
		hangQt = true; hangQtEnter = 0; hangQtTime = 0; hangNote = $"quick turn {turn:0} deg from {look:0} ({(hangLeft ? "left" : "right")})";
	}
	
	/// <summary>
	/// Hang.QuickTurn.TargetAngle (kernel a0350800) from ClimbSystem.HangYawDegreesFloat y (0..360; not locked here: the look against the wall) and
	/// IsLeft: looking at the wall (under 90 or over 270) y less half a turn, y first unwrapped toward her side (left: under 180 -> + 360; right:
	/// over 180 -> - 360); looking away y itself (left: y - 360). Added to her look it leaves her looking straight away from the wall, or back at it.
	/// </summary>
	static float HangTurnTarget( float y, bool left ) => y < 90 || y > 270 ? (left ? (y < 180 ? 360 + y : y) : (y > 180 ? y - 360 : y)) - 180 : left ? y - 360 : y;

	bool shimmyLeft, shimmyFast, shimmyBlocked; string shimmyNote = "-";

	/// <summary>HangClimbLeft / Right: its sequence (the chooser's not-hanging-free entry; hanging free is not detected yet), fast while sprinting.</summary>
	bool BeginShimmy( bool left )
	{
		bool fast = !held.Walk; // Input.IsSprinting: Left Shift NOT held on the keyboard (MatchValidState)
		// HangClimbLeftChooser: HangFreeClimbLeft(Fast)SyncPointBlendSpace when ClimbSystem.HangFree (its master HangFreeShimmyLeft(Fast)Seq), else the wall's
		var q = (hangFree ? FaithPoses.Sequence( (left ? "HangFreeShimmyLeft" : "HangFreeShimmyRight") + (fast ? "FastSeq" : "Seq") ) : null)
			?? FaithPoses.Sequence( (left ? "HangClimbLeft" : "HangClimbRight") + (fast ? "FastSeq" : "Seq") ) ?? FaithPoses.Sequence( left ? "HangClimbLeftSeq" : "HangClimbRightSeq" );
		if ( q is null ) return false;
		hang = Hangs.Climb; hangSeq = q; hangTick = 0; shimmyLeft = left; shimmyFast = q.Name.Contains( "Fast" ); shimmyBlocked = false;
		hangYawShown = YawOf( -hangN ); Change( 10 ); hangNote = q.Name;
		return true;
	}

	/// <summary>
	/// The FollowLedgeDriver (0x142f0c1e0, the HangClimb nodes' DriverTag "HangDriver"): the clip's own way (its trajectory track) moves the ledge
	/// point along; from 0.3 m out of the wall at that point a 1 m probe runs into it - two columns 0.12 m apart, bands at -0.32 / 0.16 / 0.24 /
	/// 0.32 m about the point (0x142f25160 places them from the probe's position) - and the ledge refine; a ledge she can hang from (CanHang)
	/// becomes the new ledge frame: facing into the wall (its normal flattened), at the top + 0.02 m along the normal; Connect is aligned onto it
	/// with weight 1 (0x142f3db00). Nothing to hang from: ClimbSystem.IsBlocked, she stays. Not traced: 0x142f12190 / 0x142ee56f0 (a 0.3 m
	/// check merged into the result), the material callback, CollisionLayer 14's collision move.
	/// </summary>
	Vector3 ShimmyStep( Vector3 here, float dt, bool allowSide, bool stickLeft, bool stickRight )
	{
		var q = hangSeq; bool held1 = shimmyLeft ? stickLeft : stickRight;
		float prev = MathF.Max( 0, hangTick - dt * 60 ), now = hangTick; bool wrapped = false;
		// the way the clip goes this update (its trajectory track, metres, her frame): the normal climb loops (its looping blend space), the fast
		// one goes back from LoopOutBranch to LoopInBranch while it goes on
		Vector3 d;
		if ( !shimmyFast && now >= q.Ticks && held1 && !shimmyBlocked )
		{ wrapped = true; d = ShimmyWay( q, prev, q.Ticks ) + ShimmyWay( q, 0, now - q.Ticks ); hangTick = now - q.Ticks; }
		else
		{
			d = ShimmyWay( q, prev, MathF.Min( now, q.Ticks ) );
			// the node's self transition: out at the LoopOutBranch point (crossed this step), in at the sequence's LoopInBranch (BranchInWindowTag),
			// the overshoot carried on and the way from the in point added
			if ( shimmyFast && held1 && !held.Walk && q.Crossed( "LoopOutBranch", prev, now ) && q.BranchIns.FirstOrDefault( b => b.What == "LoopInBranch" ) is { } loopIn
				&& q.Branches.FirstOrDefault( b => b.What == "LoopOutBranch" ) is { } loopOut && loopIn.From < loopOut.From )
			{ wrapped = true; float over = now - loopOut.From; d = ShimmyWay( q, prev, loopOut.From ) + ShimmyWay( q, loopIn.From, loopIn.From + over ); hangTick = loopIn.From + over; }
		}
		d *= Metre;
		var r0 = Rotation.FromYaw( hangYawShown );
		var moved = hangL + r0.Forward * d.x + r0.Left * d.y;
		// the probe
		var n = hangN.WithZ( 0 ).Normal; var into = Rotation.FromYaw( YawOf( -n ) );
		var origin = moved + n * 0.3f * Metre; float[] h = { -0.32f, 0.16f, 0.24f, 0.32f };
		var a1 = Column( origin + into.Left * 0.12f * Metre, into, h, origin, 1f );
		var b1 = Column( origin - into.Left * 0.12f * Metre, into, h, origin, 1f );
		// the same rule as the analysis (0x142f12e10): both columns on one ledge, their midpoint; one alone is no ledge (blocked)
		var o = a1.Type == ObstacleLedge && b1.Type == ObstacleLedge && Vector3.Dot( a1.Normal, b1.Normal ) > 0.92f ? b1 with { Position = (a1.Position + b1.Position) * 0.5f, Normal = (a1.Normal + b1.Normal).Normal } : new Obstacle();
		// the free-climb query (0x142f0c1e0 -> 0x142f12190, radius 0.3; its centre here the ledge point the clip's way reached: INFERRED)
		if ( SplineLedge( moved, 0.3f, origin, here ) is { } sl ) o = sl;
		bool found = false, canHang = true;
		if ( o.Type == ObstacleLedge && (o.Spline || LedgeTop( ref o, origin, o.GapLo, o.GapHi, out canHang, out _ )) && canHang && (PamMovementExclusionEntity.At( Scene, o.Position ) & PamMovementExclusionEntity.Hang) == 0 )   // nor in a volume that forbids it (0x142f0c1e0)
		{
			// along the ledge she stays where the clip's way took her (INFERRED: the FollowLedge driver's own placement along the ledge is not
			// read; the analysis now gives the two columns' midpoint, 0x142f12e10)
			var nn = o.Normal.WithZ( 0 );
			if ( nn.Length > 1e-3f )
			{
				nn = nn.Normal; var side = Rotation.FromYaw( YawOf( -nn ) ).Left; float along = Vector3.Dot( moved - o.Position, side );
				// a free-climb line: its point is held 0.32 m from the line's end, so there she stops (blocked: INFERRED - the game's flag for it not traced)
				if ( o.Spline && MathF.Abs( along ) > 0.05f * Metre ) found = false;
				else { var top = o.Spline ? o.Position : o.Position + side * along; hangL = top + nn * 0.02f * Metre; hangN = nn; hangYawShown = YawOf( -nn ); found = true; LayerHolds( Holding.Ledge, o.Thing, o.Shape ); }
			}
		}
		shimmyBlocked = !found; shimmyNote = found ? "follow" : "blocked";
		hangYawShown = BlendedYaw( hangYawShown ); var to = hangL - Rotation.FromYaw( hangYawShown ) * Blended( ConnectModel( q, Math.Min( hangTick, q.Ticks ) ) );
		// out: the stick let go (the normal at once; the fast one in MoveOut or at its end), AllowHangClimbLeftRight lost, blocked at its end;
		// the fast one back to the normal when no longer sprinting (MoveOut)
		bool atEnd = hangTick >= q.Ticks || q.Open( "EndBranch", hangTick );
		bool stop = !allowSide || (!shimmyFast && !held1) || (shimmyFast && !held1 && (q.Open( "MoveOut", hangTick ) || atEnd)) || (shimmyBlocked && atEnd) || (!wrapped && atEnd && !shimmyFast && !held1);
		if ( !stop && shimmyFast && held.Walk && q.Open( "MoveOut", hangTick ) ) { BeginShimmy( shimmyLeft ); return to; }
		if ( stop || (shimmyFast && atEnd) )
		{
			hangRest = to; hang = Hangs.Idle; hangSwitching = false; float look = HangLook(); hangLeft = !(look > 0 && look < 180);
			var idle = FaithPoses.Sequence( hangLeft ? "HangIdleLeftSeq" : "HangIdleRightSeq" );
			if ( idle is not null ) { hangSeq = idle; hangTick = 0; Change( 10 ); hangNote = idle.Name; }
		}
		return to;
	}

	/// <summary>The sequence's clip way (its trajectory track) between two ticks, metres in her frame (x ahead, y to her left).</summary>
	Vector3 ShimmyWay( FaithSequence q, float from, float to )
	{
		if ( q.Cuts.Count == 0 || FaithPoses.Get( q.Cuts[0].Clip ) is not { Way: { Length: > 1 } way } ) return Vector3.Zero;
		Vector3 At( float tick ) { float f = Math.Clamp( SequenceFrame( q.Cuts[0], tick ), 0, way.Length - 1 ); int i = Math.Min( (int)f, way.Length - 2 ); return Vector3.Lerp( way[i], way[i + 1], f - i ); }
		return At( to ) - At( from );
	}

	/// <summary>
	/// JumpFromSplineOrHang: JumpFromSplineDatabase's hang rows (CurrentMove Hang) by Hang.QuickTurn.IsLeft (the idle's side) and
	/// HangDirectionBack: Hang(Back)Left/RightJumpOffSeq, whose DriverTag plays HangAndPipeJumpDriver from its first tick (1.1 m up, 7.2 m/s,
	/// UseLookDirAngleLimit 180: from standing still, along the look). The node sets Character.JumpStartPosition and Wallrun.HasJumped;
	/// CurrentMove Hang is reset on leaving the Hang node.
	/// </summary>
	Vector3 HangJump( Vector3 here, float dt, bool lookBack )
	{
		var t = FaithPoses.Table( "MovementSystem.JumpFromSplineDatabase" );
		string pick = t?.PickGame( n => n switch
		{
			"MovementSystem.CurrentMove" => 18, "Input.Back" => held.Move.x < -0.5f ? 1 : 0, "Hang.QuickTurn.IsLeft" => hangLeft ? 1 : 0,
			"HangDirectionBack" => lookBack ? 1 : 0, _ => 0,
		} );
		var setting = FaithDrivers.Falls.GetValueOrDefault( "HangAndPipeJumpDriver" );
		if ( setting is null || FaithPoses.Sequence( pick ) is not { } q ) { hangNote = $"no jump off ({pick ?? "none"})"; return Vector3.Zero; }
		hang = Hangs.None; hangSeq = null; hangSwitching = false; currentMove = 0;
		var ahead = Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward;
		airborne = true; arc = FaithArc.Begin( setting, F( here / Metre ), F( Vector3.Zero ), F( ahead ), FaithDrivers.Gravity ); meant = null;
		jumpStart = here; jumpStartZ = here.z; hasJumped = true; rollTaps = 0; seq = null; falls = false; airTick = 0; fallX = 0;
		airSeq = q; Change( 15 ); shows = Shows.Air; node = -1; hangNote = q.Name;
		Controller.PreventGrounding( 0.2f );
		arc.Time += dt; var to = S( arc.At( arc.Time ) ) * Metre; meant = to;
		return (to - here) / dt;
	}

	/// <summary>HangHeaveUp: HangHeaveUpDatabase by the drop behind (HangHeaveOverSeq over 0.5 m, else HangHeaveUpSeq); its HangHeaveUpDriver is a
	/// VaultDriverAsset, played by the vault's placement from where Connect is now, the ledge and the end found when she grabbed.</summary>
	Vector3 HeaveUp( Vector3 here, float dt )
	{
		var t = FaithPoses.Table( "MovementSystem.HangHeaveUpDatabase" );
		string pick = t?.PickGame( n => n switch { "ClimbSystem.Obstable.BehindHeight" => hangBehind.BehindHeight, "ClimbSystem.HangFree" => hangFree ? 1 : 0, _ => 0 } );
		if ( FaithPoses.Sequence( pick ) is not { Vault: { } } q ) { hangNote = $"no heave ({pick ?? "none"})"; return Vector3.Zero; }
		var yaw = hangYawShown; hang = Hangs.None; hangSeq = null;
		vault = q; vaultTick = 0; vaultYaw = yaw; vaultHeave = true; LayerOverLedge(); vaultL = hangL; vaultE = q.VaultEnd?.EndsWith( "Min" ) == true ? hangBehind.Min : hangBehind.Max;
		vaultJ0 = here + Rotation.FromYaw( yaw ) * ConnectModel( q, 0 ); vaultB = here; vaultPre = 1; vaultPost = 1; vaultPostSet = true; vaultEndSpeed = 0;
		Change( 10 ); shows = Shows.Vault; vaultNote = q.Name; hangNote = q.Name;
		return VaultStep( here, dt );
	}

	/// <summary>HangDrop: HangDropChooser (HangEndSeq, or HangFreeEndSeq when hanging free) as she lets go and falls.</summary>
	Vector3 Drop( Vector3 here, float dt )
	{
		hang = Hangs.None; hangSeq = null; jumpStart = here; jumpStartZ = here.z; hasJumped = false;
		var v = FallFrom( here + hangN * 0.05f * Metre, Vector3.Zero, dt );
		airSeq = FaithPoses.Sequence( hangFree ? "HangFreeEndSeq" : "HangEndSeq" ) ?? FaithPoses.Sequence( "HangEndSeq" ); falls = airSeq is null; hangNote = "drop";   // HangDropChooser by ClimbSystem.HangFree
		return v;
	}

	/// <summary>Character.AimPitch.SpringFloat (kernel a0350800): LinearSpringFilter(Character.LookPitch, 0.08, 0.8) per 60 Hz tick (0x142bb3de0:
	/// x' = ((in - x) k - v c) dt^2 + v dt + x, v = (x' - x) / dt; the first update takes the input).</summary>
	float aimSpring, aimSpringV, aimSpringTicks; bool aimSpringOn; string idleNote = "-";
	void AimSpring( float dt )
	{
		float input = -Controller.EyeAngles.pitch * MathF.PI / 180; while ( input > MathF.PI ) input -= 2 * MathF.PI; while ( input < -MathF.PI ) input += 2 * MathF.PI;
		if ( !aimSpringOn || !float.IsFinite( aimSpring ) ) { aimSpring = input; aimSpringV = 0; aimSpringOn = true; aimSpringTicks = 0; return; }
		aimSpringTicks += dt * 60;
		for ( int k = 0; k < 8 && aimSpringTicks >= 1; k++, aimSpringTicks -= 1 )
		{
			float x = ((input - aimSpring) * 0.08f - aimSpringV * 0.8f) + aimSpringV + aimSpring;
			aimSpringV = x - aimSpring; aimSpring = x;
		}
		if ( aimSpringTicks > 1 ) aimSpringTicks = 0;
		if ( !float.IsFinite( aimSpring ) || !float.IsFinite( aimSpringV ) ) { aimSpring = 0; aimSpringV = 0; }
	}

	/// <summary>
	/// The hang idle's main layer (HangIdleRight/LeftContext Database rows, layer 0): on a wall HangIdle*BlendSpace - HangClimbIdle*_Full_Down
	/// (-0.45), _Full (0), _Full_Up (0.7) over Character.AimPitch.SpringFloat, each at the look phase (PhaseControllers); hanging free
	/// HangFreePose*_BlendSpace - 22 / 19 poses over the hang yaw (0..360) and the spring (-1..1). The additive layers (and the free hang's
	/// leg / arm one, masked) are not built.
	/// </summary>
	(FaithPoses.Clip Clip, float Time, float W)[] HangIdleClips( float? yaw = null, float? pitch = null )
	{
		string name = hangFree ? (hangLeft ? "HangFreePoseLeft_BlendSpace" : "HangFreePoseRight_BlendSpace") : (hangLeft ? "HangIdleLeftBlendSpace" : "HangIdleRightBlendSpace");
		if ( FaithPoses.Space( name ) is not { } sp || sp.At.Length == 0 ) return Array.Empty<(FaithPoses.Clip, float, float)>();
		float p = pitch ?? aimSpring; float[] w;
		if ( hangFree ) w = sp.Weights( Math.Clamp( yaw ?? hangLookNow, 0, 360 ), Math.Clamp( p, -1, 1 ) );
		else
		{
			// a line of items (their triangles are flat): between the two neighbours along X
			w = new float[sp.At.Length]; float x = Math.Clamp( p, sp.At.Min( a => a.x ), sp.At.Max( a => a.x ) );
			int lo = -1, hi = -1; for ( int i = 0; i < sp.At.Length; i++ ) { if ( sp.At[i].x <= x && (lo < 0 || sp.At[i].x > sp.At[lo].x) ) lo = i; if ( sp.At[i].x >= x && (hi < 0 || sp.At[i].x < sp.At[hi].x) ) hi = i; }
			if ( lo < 0 ) lo = hi; if ( hi < 0 ) hi = lo; float span = sp.At[hi].x - sp.At[lo].x, u = span > 1e-5f ? (x - sp.At[lo].x) / span : 0; w[lo] += 1 - u; w[hi] += u;
		}
		var list = new List<(FaithPoses.Clip, float, float)>();
		for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 1e-4f && sp.Clip[i] is { } cn && FaithPoses.Get( cn ) is { } c ) list.Add( (c, hangPhase * c.Length, w[i]) );
		if ( yaw is null && pitch is null ) idleNote = string.Join( " ", list.Select( i => $"{i.Item1.Name}:{i.Item3:0.00}" ) ) + $" (pitch {p:0.00})";
		return list.ToArray();
	}

	/// <summary>Connect of some weighted clips: the place by the weights, the turn of the heaviest.</summary>
	Transform ClipsConnect( (FaithPoses.Clip Clip, float Time, float W)[] items )
	{
		int connect = Array.IndexOf( FaithPoses.Bones ?? Array.Empty<string>(), "Connect" ); if ( connect < 0 || items.Length == 0 ) return global::Transform.Zero;
		var parents = FaithPoses.Parents; var chain = new List<int>(); for ( int b = connect; b >= 0 && chain.Count < 64; b = parents[b] ) chain.Add( b );
		// the turn by the weights too, as the pose sum blends every joint (Connect among them) - not the heaviest item's: with the look the
		// heaviest of the reach poses changed and her body (solved from Connect) turned 30 / 60 deg at once, and the look limit centred on it
		// with it (user 2026-12-21: free hang, ladders and pipes "snappy", the camera held)
		var pos = Vector3.Zero; float sum = 0; var q = System.Numerics.Vector4.Zero;
		foreach ( var (c, time, w) in items )
		{
			var m = global::Transform.Zero; bool first = true;
			for ( int i = chain.Count - 1; i >= 0; i-- ) { var l = SampleBone( c, time, chain[i] ); m = first ? l : m.ToWorld( l ); first = false; }
			pos += m.Position * w; sum += w;
			var v = new System.Numerics.Vector4( m.Rotation.x, m.Rotation.y, m.Rotation.z, m.Rotation.w ); if ( System.Numerics.Vector4.Dot( v, q ) < 0 ) v = -v; q += v * w;
		}
		var turn = q.LengthSquared() > 1e-12f ? new Rotation( q.X, q.Y, q.Z, q.W ).Normal : Rotation.Identity;
		return new Transform( sum > 0 ? pos / sum : Vector3.Zero, turn );
	}
}
