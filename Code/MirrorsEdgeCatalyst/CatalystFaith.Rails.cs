using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Ladders and pipes (the Ladder and Pipe Stateflow Nodes, Faith.Ladder / Faith.PipeClimb; C:/FrostbitePort/reference/faith_map/splines/
// SPLINE_MAP.md, read 2026-12-21). Found by the spline queries (Forward: 0.3 m round, 0.4 m ahead and 1.8 m up along her look; Floor: 0.5 m,
// 0.5 m ahead at her feet), entered by the rules of kernel a0350800 (CanEnter, TrajectoryFacesSpline, IsVeryClose, IsMovingTowards), started
// from <Ladder|Pipe>StartFromTop / FromBottomOrMiddle tables, held on the line by the spline drivers (IntoSplineDriver 0x142f0dc00:
// the align joint from where it was onto the line by the driver window's weight; FollowSplineDriver 0x142f0cb60: the clip's own rise moves
// her along the line, clamped short of its ends, the point plus the driver's offset along the facing axis), and left by the nodes' ways out.
// The climb, down and idle nodes hold her by their own DriverTags (LadderUp / LadderDown / LadderDownFast / LadderIdle: OnLadderDriverAlignRotation,
// ClimbUp / PipeIdle: OnPipeDriverAlignRotation, over the whole node; read 2026-12-21), the starts and exits by their sequences' drivers.
// Stand-ins, said plainly (GAPS.md): the spline object's nearest point (a segment's, the query radius alone); after a start's own drivers
// end (no node driver there) the last one goes on; the exits' LedgeAlign / Walking / Collision drivers play the sequence's own trajectory
// from where she was; HasFloor at the ladder's foot = a floor within 0.32 m; the cooldown (SplineSystem.CooldownTicks, read by the
// processors as CooldownTimer, its use not located) is not applied. LadderDownFast is not entered: its only way in is LadderDown's at
// LoopOutBranch, listed after LadderDown's own loop with a narrower entry, so it is reachable only if the state flow does not take the
// first passing transition - the ANT runtime's order is not read (GAPS #16).

/// <summary>A spline driver's settings (IntoSplineDriverAsset / FollowSplineDriverAsset with their SplineDriverAsset base; SPLINE_MAP 4).</summary>
static class FaithRailDriver
{
	/// <summary>SmoothAlign: her joint comes in along a curve; Collision: swept along the line; Keep: an Into driver without an IntoSpline (the line she is on
	/// stays); Speed: the ForwardSpeed state she goes along the line by.</summary>
	public sealed record Setting( bool Into, bool Floor, float Offset, int AlignMode, float StartOffset, float EndOffset, bool AlignJoint, bool AlignRotation, bool Clamp,
		bool SmoothAlign = false, bool Collision = false, bool Keep = false, string Speed = null );
	static readonly Dictionary<string, Setting> all = new();
	public static void Clear() { lock ( all ) all.Clear(); }

	/// <summary>Reads a spline driver's settings (once) and gives "@id" for its window's name; "" for any other driver.</summary>
	public static string Note( AntPackage p, AntPackage.Item d )
	{
		if ( d.TypeName is not ("IntoSplineDriverAsset" or "FollowSplineDriverAsset") ) return "";
		string id = "@" + d.Guid( "__guid" ).ToString( "N" )[..8];
		AntPackage.Item b = default; for ( var up = d.Base; up.Valid; up = up.Base ) if ( up.TypeName == "SplineDriverAsset" ) { b = up; break; }
		if ( !b.Valid ) return id;
		bool into = d.TypeName == "IntoSplineDriverAsset";
		string query = into && p.Find( d.Guid( "IntoSpline" ) ) is { Valid: true } v ? v.String( "__name" ) : "";
		var s = new Setting( into, query.Contains( "Floor" ), b.Struct( "TranslationOffset" ).Float( "x" ), b.Int( "AlignMode" ), b.Float( "StartOffset" ), b.Float( "EndOffset" ),
			b.Guid( "AlignJoint" ) != default, !into && d.Int( "AlignRotation" ) != 0, into || d.Int( "ClampPosition" ) != 0,
			into && d.Int( "SmoothAlign" ) != 0, !into && d.Int( "Collision" ) != 0, into && query.Length == 0, p.Find( b.Guid( "ForwardSpeed" ) ) is { Valid: true } fs ? fs.String( "__name" ) : null );
		lock ( all ) all[id] = s;
		return id;
	}

	public static Setting Get( string what ) { int k = what?.LastIndexOf( '@' ) ?? -1; if ( k < 0 ) return null; lock ( all ) return all.GetValueOrDefault( what[k..] ); }
}

public sealed partial class CatalystFaithMode
{
	enum Rails { None, Start, Up, Idle, Down, DownFast, ExitTop, ExitBottom }
	Rails rail; CatalystRails.Line railLine; FaithSequence railSeq; FaithSequenceLine railBlend; FaithBlendSpace railSpace;
	float railTick, railT, railMin, railMax, railYaw, railRise; string railNote = "-"; bool railFloor;
	/// <summary>The driver running and where it started: its window, its settings, the align joint's (or her) place and her yaw then.</summary>
	FaithSequence.Window railDriver; FaithRailDriver.Setting railSet, railFollow; Vector3 railJ0; float railYaw0; Vector3 railExitAt; float railExitYaw;
	string railDebug = "-";

	/// <summary>What a spline query found (the processor's outputs): the hit, horizontal distance from her, distances to the line's ends along it.</summary>
	readonly record struct RailFound( CatalystRails.Hit Hit, float Distance, float ToStart, float ToEnd )
	{
		public CatalystRails.Line Line => Hit.Line;
		public Vector3 Normal => Hit.Line.Normal;
	}

	/// <summary>
	/// A spline query (setup 0x142edd560, search 0x142f13980): the centre her trajectory plus the look-turned offset (ahead, up), the nearest
	/// line within the radius, then the search's drops: a pipe whose nearest point is past an end; a line behind her (ladders and pipes must
	/// be in front); a line the line of sight from her body (trajectory .. 1.5 m up) to the point stops more than 0.32 m short of.
	/// </summary>
	RailFound? FindRail( Vector3 here, float ahead, float up, float radius )
	{
		var look = Rotation.FromYaw( Controller.EyeAngles.yaw );
		var centre = here + look * new Vector3( ahead, 0, up ) * Metre;
		if ( NearestLine( centre, radius * Metre, true, true, railLine ) is not { } hit ) return null;
		if ( hit.Line.Pipe && (hit.T < 0 || hit.T > 1) ) return null;
		var flatLook = look.Forward.WithZ( 0 ).Normal; if ( Vector3.Dot( (hit.Point - here).WithZ( 0 ), flatLook ) < 0 ) return null;
		var bodyTop = here + Vector3.Up * 1.5f * Metre; float s = Math.Clamp( (hit.Point.z - here.z) / (bodyTop.z - here.z), 0, 1 ); var from = Vector3.Lerp( here, bodyTop, s );
		var tr = Scene.Trace.Ray( from, hit.Point ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water", "ladder" ).Run();
		if ( tr.Hit && (hit.Point - tr.HitPosition).Length > 0.32f * Metre ) return null;
		float len = hit.Line.Length / Metre;
		var nearest = hit.Line.At( Math.Clamp( hit.T, 0, 1 ) );
		return new RailFound( hit, (nearest - here).WithZ( 0 ).Length / Metre, MathF.Abs( hit.T ) * len, MathF.Abs( 1 - hit.T ) * len );
	}

	RailFound? RailForward( Vector3 here ) => FindRail( here, 0.4f, 1.8f, 0.3f );
	RailFound? RailFloor( Vector3 here ) => FindRail( here, 0.5f, 0, 0.5f );

	/// <summary>Her trajectory's forward (the AITrajectory's facing): where her body faces.</summary>
	Vector3 TrajectoryForward => Rotation.FromYaw( BodyYaw() ).Forward.WithZ( 0 ).Normal;

	/// <summary>SplineSystem.*.TrajectoryFacesSpline: the line's normal NOT within 90 deg of her forward.</summary>
	bool FacesRail( RailFound f ) => Vector3.Dot( f.Normal, TrajectoryForward ) < 0;

	/// <summary>SplineSystem.Forward.<Ladder|Pipe>.CanEnter: facing the line's -normal within 45 (walking) / 100 deg, within 0.75 m of it, past 0.1 m above its foot.</summary>
	bool ForwardCanEnter( Vector3 here, RailFound f )
	{
		float limit = currentMove == 1 ? 45 : 100;
		float angle = MathF.Acos( Math.Clamp( Vector3.Dot( -f.Normal, TrajectoryForward ), -1, 1 ) ) * 180 / MathF.PI;
		return angle <= limit && f.Distance < 0.75f && f.ToStart > 0.1f;
	}

	/// <summary>SplineSystem.Floor.<Ladder|Pipe>.CanEnter: within 1.2 m and within 0.64 m of the top along the line.</summary>
	static bool FloorCanEnter( RailFound f ) => f.Distance < 1.2f && f.ToEnd < 0.64f;

	/// <summary>SplineSystem.Floor.IsMovingTowards: the stick pushed, its direction within 50 deg of the line's normal (over the edge from the top).</summary>
	bool MovingTowards( RailFound f, float magnitude, float angle )
	{
		if ( magnitude <= 0.01f ) return false;
		var look = Rotation.FromYaw( Controller.EyeAngles.yaw ); var dir = (look.Forward * MathF.Sin( angle ) + look.Right * MathF.Cos( angle )).WithZ( 0 ).Normal;
		return Vector3.Dot( dir, f.Normal ) > 0.642f;
	}

	/// <summary>
	/// The ground nodes' ways onto a ladder or pipe (anim_faith_flows.txt, in each node's order). Slide Start, Slide and SlideToCrouch (CurrentMove 6):
	/// a top close by with her back to the line (Floor.<kind>.CanEnter & !Floor.TrajectoryFacesSpline). CrouchWalk (CurrentMove 19; after its
	/// CrouchFwdRunStart IF !Input.CrouchHold): a top close by. The Crouch node (still) has none. Locomotion: Pipe ahead (stick forward, facing it,
	/// no ladder's top close by) before its CrouchConduit, Vault and Jump; CrouchConduit (Input.CrouchEnter) a top close by, pipe first; then, with no
	/// jump, Ladder ahead and a top very close that she moves over the edge of (IsVeryClose & IsMovingTowards).
	/// </summary>
	Vector3? RailFromGround( Vector3 here, float magnitude, float angle )
	{
		var floorHit = RailFloor( here ); bool floorCan = floorHit is { } fl && FloorCanEnter( fl );
		if ( ducks == Ducks.Slide || slideToCrouchTick >= 0 )
			return floorCan && !FacesRail( floorHit.Value ) ? BeginRail( here, floorHit.Value, true, floorHit, Vector3.Zero, "slide" ) : null;
		if ( ducks == Ducks.Crouch )
			return held.Duck && magnitude > 1.5e-5f && floorCan ? BeginRail( here, floorHit.Value, true, floorHit, Vector3.Zero, "crouch walk" ) : null;
		var fwdHit = RailForward( here );
		bool ahead = held.Move.x > 0.5f && fwdHit is { } fw && ForwardCanEnter( here, fw ) && FacesRail( fw ) && !(floorCan && !floorHit.Value.Line.Pipe);
		if ( ahead && fwdHit.Value.Line.Pipe ) return BeginRail( here, fwdHit.Value, false, floorHit, Vector3.Zero, "locomotion" );
		if ( DuckPressed && floorCan ) return BeginRail( here, floorHit.Value, true, floorHit, Vector3.Zero, "crouch conduit" );
		if ( JumpPressed ) return null;
		if ( ahead ) return BeginRail( here, fwdHit.Value, false, floorHit, Vector3.Zero, "locomotion" );
		if ( floorCan && floorHit is { } f2 && f2.Distance < 0.8f && MovingTowards( f2, magnitude, angle ) ) return BeginRail( here, f2, true, floorHit, Vector3.Zero, "locomotion (top)" );
		return null;
	}

	/// <summary>
	/// A node's way onto a ladder or pipe ahead: SplineSystem.Forward.<Ladder|Pipe>.CanEnter, with Forward.TrajectoryFacesSpline but in the
	/// wall-runs. The Jump, JumpFromSplineOrHang, Springboard, Coil, Vault, Hang, Wallrun / WallrunLow, WallClimb and its shifts have it
	/// (anim_faith_flows.txt); the callers place it in each node's order. The Hang node runs Query.FindHangSplineForward (its QueryTaskTag
	/// d1400800): the processor takes its filter's line (0.4 m ahead, 1.4 m up) when it finds one, else its own (1.8 m up) - the same Forward states.
	/// </summary>
	Vector3? RailAhead( Vector3 here, Vector3 v, string from, bool faces = true, bool ladders = true, bool pipes = true, bool hangQuery = false )
	{
		var fwd = (hangQuery ? FindRail( here, 0.4f, 1.4f, 0.3f ) : null) ?? RailForward( here );
		if ( fwd is not { } f || (f.Line.Pipe ? !pipes : !ladders) || !ForwardCanEnter( here, f ) || (faces && !FacesRail( f )) ) return null;
		return BeginRail( here, f, false, RailFloor( here ), v, from );
	}

	/// <summary>The Fall node's: one in front, facing it, Ctrl not held; or its top close by, facing it.</summary>
	Vector3? RailFromAir( Vector3 here, Vector3 v )
	{
		var floorHit = RailFloor( here ); var fwdHit = RailForward( here );
		if ( fwdHit is { } fw && ForwardCanEnter( here, fw ) && FacesRail( fw ) && !held.Duck ) return BeginRail( here, fw, false, floorHit, v, "fall" );
		if ( floorHit is { } fl && FloorCanEnter( fl ) && FacesRail( fl ) && fl.Distance < 0.8f ) return BeginRail( here, fl, true, floorHit, v, "fall (top)" );
		return null;
	}

	/// <summary>
	/// Onto the line: <Ladder|Pipe>StartFromTopChooser - from the top (Floor.<kind>.CanEnter) the FromTop table by "Entering backwards"
	/// (Floor.TrajectoryFacesSpline), CurrentMove and HangDirectionRight, else FromBottomOrMiddle by her falling speed; a row is a sequence or a
	/// signal blend space (its master's tags, its clips over the hang yaw). The node sets CurrentMove 11 (Pipe, for ladders as well). The way she
	/// comes is in m/s, as all her drivers' speeds: past 10 m/s down (a drop of 2.5 m) <Ladder|Pipe>...HardSeq, past 15 (5.7 m) ...HarderSeq, where a
	/// ladder's tears one hand off (2026-12-25: they had never played, the speed was taken over 37.5 a second time). LadderEnterBottomSeq (the step
	/// up from a walk, 0..1 m/s) never plays: its row comes after LadderStartSignalBlendSpace's (-10..1), which scores the same, and the game takes
	/// the first of equals (0x142d12380; the order checked in the game's own built table).
	/// </summary>
	Vector3? BeginRail( Vector3 here, RailFound f, bool viaFloor, RailFound? floorHit, Vector3 v, string from = "?" )
	{
		bool pipe = f.Line.Pipe; string kind = pipe ? "Pipe" : "Ladder";
		// the node she comes from sets CurrentMove the tables read: the slides 6, crouching 19 (their IntegerGameStateTags), the rest as kept
		if ( ducks == Ducks.Slide || slideToCrouchTick >= 0 ) currentMove = 6; else if ( ducks == Ducks.Crouch ) currentMove = 19;
		bool fromTop = floorHit is { } fl && fl.Line == f.Line && FloorCanEnter( fl );
		// her facing from the node she is in (BodyYaw reads that node's state, so before it is left)
		float yawWas = BodyYaw(); var nWas = hangN;
		var line = f.Line; railLine = line; hangN = line.Normal; float look = HangLook();
		bool floorFaces = floorHit is { } fh && FacesRail( fh );
		var t = FaithPoses.Table( kind + (fromTop ? "StartFromTopDatabase" : "StartFromBottomOrMiddleDatabase") );
		string pick = t?.PickGame( n => n switch
		{
			"SplineSystem.Floor.TrajectoryFacesSpline" or "Entering backwards" => floorFaces ? 1 : 0, "MovementSystem.CurrentMove" or "CurrentMove" => currentMove,
			"HangDirectionRight" => look > 0 && look < 180 ? 1 : 0, "Character.FallingSpeed" => v.z, _ => 0,
		} );
		railBlend = FaithPoses.Line( pick ); railSpace = null;
		railSeq = railBlend is not null ? FaithPoses.Sequence( railBlend.Master ) : FaithPoses.Sequence( pick );
		if ( railSeq is null ) { railLine = null; railBlend = null; hangN = nWas; railNote = $"no start ({pick ?? "none"}, from {from})"; return null; }
		hang = Hangs.None; hangSeq = null; vault = null; wall = null; wallSeq = null; wallLow = false; wallMove = WallMoves.None; arc = null; meant = null; airSeq = null; falls = false; landPrepare = 0;
		springboarding = false; coiled = false; coilArc = null; seq = null; seqSteers = false; ducks = Ducks.None; slideToCrouchTick = -1;
		airborne = true; currentMove = 11; railFloor = viaFloor; rail = Rails.Start; railTick = 0; railDriver = null; railSet = null; railFollow = null; railHeld = false; railRise = RiseNow();
		railYaw = yawWas; railT = Math.Clamp( (here.z - line.A.z) / MathF.Max( 1e-3f, line.B.z - line.A.z ), 0, 1 );
		hangLeft = !(look > 0 && look < 180); hangSwitching = false; hangQt = false;
		Change( 10 ); shows = Shows.Rail; node = -1; railNote = $"{pick} ({(fromTop ? "top" : "bottom/middle")}, from {from})";
		return RailStep( here, 1f / 60 );
	}

	/// <summary>The spline driver running at the tick: an IntoSpline in its window first (the one of the query she came by), else a FollowSpline.</summary>
	FaithSequence.Window RailDriverAt( float tick )
	{
		if ( railSeq is null ) return null;
		var on = railSeq.Drivers.Where( d => tick >= d.From && tick <= d.To && FaithRailDriver.Get( d.What ) is not null ).ToList();
		var into = on.Where( d => FaithRailDriver.Get( d.What ).Into ).OrderByDescending( d => FaithRailDriver.Get( d.What ).Floor == railFloor ).FirstOrDefault();
		return into ?? on.FirstOrDefault( d => !FaithRailDriver.Get( d.What ).Into );
	}

	/// <summary>
	/// The node's own spline driver, where the sequence has none at the tick: LadderUp / LadderDown / LadderDownFast / LadderIdle hold her by
	/// OnLadderDriverAlignRotation, ClimbUp / PipeIdle by OnPipeDriverAlignRotation (DriverTags over the whole node; splines/SPLINE_MAP 8).
	/// </summary>
	FaithSequence.Window RailNodeDriver() =>
		FaithPoses.GameNode( RailNodeName() )?.Drivers.FirstOrDefault( w => FaithRailDriver.Get( w.What ) is not null ) is { } nw ? nw with { From = 0, To = float.MaxValue } : null;

	/// <summary>The Faith.Ladder / Faith.PipeClimb node she is in (its own tags: drivers, steering and camera constraints).</summary>
	string RailNodeName() => railLine is null ? null : rail switch
	{
		Rails.Start => railLine.Pipe ? "PipeStart Node" : "LadderStart Node", Rails.Up => railLine.Pipe ? "ClimbUp Node" : "LadderUp Node",
		Rails.Down => "LadderDown Node", Rails.DownFast => "LadderDownFast Node", Rails.Idle => railLine.Pipe ? "PipeIdle Stateflow Node" : "LadderIdle Node",
		Rails.ExitTop => railLine.Pipe ? "PipeExitTop Node" : "LadderExitUp Node", Rails.ExitBottom => railLine.Pipe ? "PipeExitBottom Node" : "LadderExitDown Node", _ => null,
	};

	/// <summary>The clip's own height now (metres): the blend space's clips by their weights, the climb's items, or the sequence's trajectory.</summary>
	float RiseNow()
	{
		if ( railBlend is not null )
		{
			var w = railBlend.Weights( HangLook() ); float sum = 0, r = 0;
			for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 0 && FaithPoses.Get( railBlend.Sequence[i] ) is { } c ) { r += c.RiseAt( RailPhase() * c.Length ) * w[i]; sum += w[i]; }
			return sum > 0 ? r / sum : 0;
		}
		if ( railSpace is not null )
		{
			var w = railSpace.Weights( HangLook(), Math.Clamp( held.Move.WithZ( 0 ).Length, 0, 1 ) ); float sum = 0, r = 0;
			for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 0 && railSpace.Clip[i] is { } cn && FaithPoses.Get( cn ) is { } c ) { r += c.RiseAt( RailPhase() * c.Length ) * w[i]; sum += w[i]; }
			return sum > 0 ? r / sum : 0;
		}
		if ( railSeq?.Path is { Length: > 0 } path ) return path[Math.Clamp( (int)MathF.Round( Shown( railTick ) ), 0, path.Length - 1 )].Z;
		return 0;
	}

	/// <summary>Where in its master the shown clip is, 0..1.</summary>
	float RailPhase() => railSeq is null ? 0 : Math.Clamp( Shown( railTick ) / MathF.Max( 1, railSeq.Ticks ), 0, 1 );

	/// <summary>The Connect joint in her model now (the shown clips': the place by the weights, the turn of the heaviest; or the sequence's).</summary>
	Transform RailConnectT()
	{
		if ( railSeq is null || Array.IndexOf( FaithPoses.Bones ?? Array.Empty<string>(), "Connect" ) < 0 ) return global::Transform.Zero;
		if ( rail == Rails.Idle && !hangSwitching && RailIdlePose() is { Length: > 0 } idle ) return ClipsConnect( idle );
		IEnumerable<(FaithPoses.Clip Clip, float W)> items;
		if ( railBlend is not null ) { var w = railBlend.Weights( HangLook() ); items = Enumerable.Range( 0, w.Length ).Where( i => w[i] > 0 ).Select( i => (FaithPoses.Get( railBlend.Sequence[i] ), w[i]) ); }
		else if ( railSpace is not null ) { var w = railSpace.Weights( HangLook(), Math.Clamp( held.Move.WithZ( 0 ).Length, 0, 1 ) ); items = Enumerable.Range( 0, w.Length ).Where( i => w[i] > 0 && railSpace.Clip[i] is not null ).Select( i => (FaithPoses.Get( railSpace.Clip[i] ), w[i]) ); }
		else return ConnectModelT( railSeq, Math.Min( Shown( railTick ), railSeq.Ticks ) );
		var list = items.Where( x => x.Clip is not null ).Select( x => (x.Clip, RailPhase() * x.Clip.Length, x.W) ).ToArray();
		return list.Length > 0 ? ClipsConnect( list ) : global::Transform.Zero;
	}
	Vector3 RailConnect() => RailConnectT().Position;
	/// <summary>Her yaw when Connect, turned so in her model, is turned to the line.</summary>
	float RailFacing( Rotation connect ) => (Rotation.FromYaw( YawOf( -railLine.Normal ) ) * RailRest() * connect.Inverse).Angles().yaw;

	/// <summary>
	/// Connect's turn when she faces the line: the line's idle pose at the hang yaw 0 and the spring 0 (PipeIdlePoseRight / LadderIdlePoseRight
	/// _BlendSpace). The align (0x142f3db00) turns Connect onto the driver's target frame; how that frame is built from the axis' yaw against
	/// Connect's own axes: its game x axis on the target's (0x142f17db0 takes the side by it; read 2026-12-25), which is the turn it has in this pose.
	/// </summary>
	Rotation RailRest()
	{
		string name = railLine?.Pipe == true ? "PipeIdlePoseRight_BlendSpace" : "LadderIdlePoseRight_BlendSpace";
		if ( FaithPoses.Space( name ) is not { } sp || sp.At.Length == 0 ) return Rotation.Identity;
		var w = sp.Weights( 0, 0 ); var list = new List<(FaithPoses.Clip, float, float)>();
		for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 1e-4f && sp.Clip[i] is { } cn && FaithPoses.Get( cn ) is { } c ) list.Add( (c, 0, w[i]) );
		return list.Count > 0 ? ClipsConnect( list.ToArray() ).Rotation : Rotation.Identity;
	}

	/// <summary>
	/// Where a driver with an align joint puts her: Connect onto the target (the line's point plus the offset along the target's facing, turned to
	/// the axis' frame), from where it was by the weight (0x142f3db00: moved and turned, slerp), her trajectory solved from it - so the poses
	/// that turn Connect (looking round, switching hands) turn her trajectory instead of swinging the hands off the line. AlignRotation 0
	/// (0x142f3e2e0) pins the position only.
	/// </summary>
	(Vector3 Placed, float Yaw) RailAlign( FaithRailDriver.Setting s, Vector3 point, float axisYaw, float w, bool turn )
	{
		var ct = RailConnectT();
		var target = point + Rotation.FromYaw( axisYaw ).Forward * s.Offset * Metre;
		var j = railJ0 + (target - railJ0) * w;
		float yaw = railYaw;
		if ( turn ) { var rot = Rotation.Slerp( railConnectRot0, Rotation.FromYaw( axisYaw ) * RailRest(), w ); yaw = (rot * ct.Rotation.Inverse).Angles().yaw; }
		return (j - Rotation.FromYaw( yaw ) * Blended( ct.Position ), yaw);
	}
	Rotation railConnectRot0 = Rotation.Identity; bool railAxisFlip, railHeld; float railAxisShown;
	readonly List<string> railRestarts = new(); readonly List<float> railYawTrail = new();   // debug: the drivers' restarts, the last yaws

	/// <summary>
	/// A driver's start (0x142f1f590): t of its reference point (the align joint's world place, or hers), the clamp from Start / EndOffset;
	/// Connect's world place and turn as the align's "from". The axis' sign (0x142f17db0) is taken against the x axis of the turn it is given: with an
	/// align joint the joint's own (0x142efae80, read 2026-12-25), not hers - Connect's x points at the line in every pose on it, however far she has
	/// turned round to look (to 180 deg), and in the starts from the top, where she walks off with her back to it. By her own facing a climb or an idle
	/// begun while she looked round put her on the line the wrong way round, half a turn off, and the look limit fought it (user 2026-12-24).
	/// A driver without the joint that goes on from another on the line keeps its side (ours: beside the joint's driver its own start is not told apart).
	/// </summary>
	void RailDriverStart( FaithRailDriver.Setting s, Vector3 here, float len )
	{
		var ct = RailConnectT(); var body = Rotation.FromYaw( railYaw );
		var reference = s.AlignJoint ? here + body * ct.Position : here; railJ0 = reference; railConnectRot0 = body * ct.Rotation;
		// the game's x axis is s&box's left (Connect at rest is turned -90 against her: it then points where she faces)
		if ( s.AlignJoint || !railHeld ) railAxisFlip = Vector3.Dot( RailAxis( s ), s.AlignJoint ? railConnectRot0 * Vector3.Left : body.Forward ) < 0;
		railHeld = true;
		railRestarts.Add( $"{rail}@{railTick:0} yaw {railYaw:0} prevyaws {string.Join( "/", railYawTrail.Select( y => y.ToString( "0" ) ) )} ct {ct.Rotation.Angles().yaw:0} flip {railAxisFlip}" ); if ( railRestarts.Count > 8 ) railRestarts.RemoveAt( 0 );
		railT = (reference.z - railLine.A.z) / MathF.Max( 1e-3f, railLine.B.z - railLine.A.z );
		railMin = s.StartOffset / MathF.Max( 1e-3f, len ); railMax = 1 - s.EndOffset / MathF.Max( 1e-3f, len );
		railT = Math.Clamp( railT, railMin, MathF.Max( railMin, railMax ) );
	}

	/// <summary>
	/// SlideDownBlendSpace, the line's idle layer 2 (mask FaithTrajectoryTranslation: only her trajectory's motion comes from it): over
	/// SplineSystem.LadderPipe.Climb.MagnitudeUpDown (Input.CrouchHold ? -1 : Input.MagnitudeUpDown), limited per tick (down 0.1, up 0.5; its
	/// acceleration limit not applied, as the mount's other signals), PipeClimbDownFast at -0.9, PipeClimbDown at -0.5, Loco_Stand at -0.2 - a
	/// line: between neighbours. No master: each clip on its own clock, looping. The blend's height change this tick is what the node's
	/// FollowSpline driver moves her along the line by: the slide down a pipe or a ladder (Ctrl, or S while she cannot climb down).
	/// </summary>
	float SlideDownRise( float dt )
	{
		if ( FaithPoses.Space( "SlideDownBlendSpace" ) is not { } sp || sp.At.Length == 0 ) return 0;
		float want = Math.Clamp( held.Duck ? -1 : Math.Clamp( held.Move.x, -1, 1 ), sp.YMin, sp.YMax );
		float ticks = dt * 60; slideSig += Math.Clamp( want - slideSig, -sp.YDec * ticks, sp.YInc * ticks );
		float y = Math.Clamp( slideSig, sp.At.Min( a => a.y ), sp.At.Max( a => a.y ) ); int lo = -1, hi = -1;
		for ( int i = 0; i < sp.At.Length; i++ ) { if ( sp.At[i].y <= y && (lo < 0 || sp.At[i].y > sp.At[lo].y) ) lo = i; if ( sp.At[i].y >= y && (hi < 0 || sp.At[i].y < sp.At[hi].y) ) hi = i; }
		if ( lo < 0 ) lo = hi; if ( hi < 0 ) hi = lo; float span = sp.At[hi].y - sp.At[lo].y, u = span > 1e-5f ? (y - sp.At[lo].y) / span : 0;
		float t0 = slideTime; slideTime += dt;
		float Delta( int i ) { if ( sp.Clip[i] is not { } cn || FaithPoses.Get( cn ) is not { } c || c.Length <= 0 ) return 0; float L = c.Length; int laps = (int)MathF.Floor( slideTime / L ) - (int)MathF.Floor( t0 / L ); return c.RiseAt( slideTime % L ) - c.RiseAt( t0 % L ) + laps * (c.RiseAt( L ) - c.RiseAt( 0 )); }
		float rise = lo == hi ? Delta( lo ) : Delta( lo ) * (1 - u) + Delta( hi ) * u;
		slideNote = $"sig {slideSig:0.00} {sp.Clip[lo]}:{1 - u:0.00} {sp.Clip[hi]}:{u:0.00} rise {rise / MathF.Max( dt, 1e-4f ):0.00} m/s";
		return rise;
	}
	float slideSig, slideTime; string slideNote = "-";

	/// <summary>The facing axis of the line for the driver (0x142f17db0 / 0x142f181b0): AlignMode's axis (ladders and pipes: the normal), its sign
	/// taken at the driver's start to agree with her facing then (the direction mode +3 is chosen once, 0x142f1f590), flat.</summary>
	float RailAxisYaw( FaithRailDriver.Setting s )
	{
		var axis = RailAxis( s ); if ( railAxisFlip ) axis = -axis;
		axis = axis.WithZ( 0 ); return axis.Length < 1e-4f ? railYaw : YawOf( axis.Normal );
	}
	Vector3 RailAxis( FaithRailDriver.Setting s ) { var n = railLine.Normal; var tangent = railLine.Tangent; return s.AlignMode switch { 0 => tangent, 2 => Vector3.Cross( tangent, n ).Normal, _ => n }; }

	/// <summary>
	/// A rail tick: the spline driver of the tick places her (Into: the align joint - or her - from where it was onto the line's point plus the
	/// offset, turned to the axis, by the window's weight; Follow: the clip's rise moves t along the line, clamped by the driver's Start /
	/// EndOffset, the point plus the offset, the align joint pinned there), then the node's ways on.
	/// </summary>
	Vector3 RailStep( Vector3 here, float dt )
	{
		float before = railTick; railTick += dt * 60; hangN = railLine.Normal;
		float look = HangLook(); hangLookNow = look;
		bool lookBack = look > 90 && look < 270, lookForward = look > 315 || look < 45;
		bool pipe = railLine.Pipe; float len = railLine.Length / Metre;
		float riseNow = RiseNow(); float rise = riseNow - railRise; railRise = riseNow;
		if ( MathF.Abs( rise ) > 0.5f ) rise = 0;   // a loop wrapped: its start again
		if ( rail == Rails.Idle && !hangSwitching ) rise += SlideDownRise( dt );   // the idle's slide-down layer (its trajectory's motion)
		var d = RailDriverAt( railTick ) ?? RailNodeDriver(); var placed = here; float yaw = railYaw;
		// the FollowSpline driver of the sequence (it runs beside an IntoSpline in the starts): what holds her once no spline driver runs
		if ( railSeq?.Drivers.FirstOrDefault( w => railTick >= w.From && railTick <= w.To && FaithRailDriver.Get( w.What ) is { Into: false } ) is { } fw ) railFollow = FaithRailDriver.Get( fw.What );
		if ( d is not null && FaithRailDriver.Get( d.What ) is { } s )
		{
			var win = d;
			if ( railDriver is null || railDriver.What != win.What || railDriver.From != win.From || railSet != s )
			{
				// the driver's start (0x142f1f590): t of its reference point (the align joint's world place, or hers) less the offset; the clamp
				railDriver = win; railSet = s; railYaw0 = railYaw; RailDriverStart( s, here, len );
			}
			float axisYaw = RailAxisYaw( s ); railAxisShown = axisYaw;
			if ( s.Into )
			{
				float w = win.To > win.From ? Math.Clamp( (railTick - win.From) / (win.To - win.From), 0, 1 ) : 1;
				if ( s.AlignJoint ) (placed, yaw) = RailAlign( s, railLine.At( railT ), axisYaw, w, true );
				else
				{
					// her trajectory itself moved and turned onto the target by the weight
					yaw = railYaw0 + Wrap( axisYaw - railYaw0 ) * w;
					placed = railJ0 + (railLine.At( railT ) + Rotation.FromYaw( axisYaw ).Forward * s.Offset * Metre - railJ0) * w;
				}
			}
			else
			{
				railT += rise / MathF.Max( 1e-3f, len ); if ( s.Clamp ) railT = Math.Clamp( railT, railMin, MathF.Max( railMin, railMax ) );
				if ( s.AlignJoint ) { railJ0 = railLine.At( railT ) + Rotation.FromYaw( axisYaw ).Forward * s.Offset * Metre; (placed, yaw) = RailAlign( s, railLine.At( railT ), axisYaw, 1, s.AlignRotation ); }
				else { if ( s.AlignRotation ) yaw = axisYaw; placed = railLine.At( railT ) + Rotation.FromYaw( axisYaw ).Forward * s.Offset * Metre; }
			}
		}
		else if ( rail is Rails.ExitTop or Rails.ExitBottom && railSeq?.Path is { Length: > 0 } path )
		{
			// the exits' own drivers (LedgeAlign / Walking / Collision): the sequence's trajectory from where she was (stand-in)
			var p = path[Math.Clamp( (int)MathF.Round( Shown( railTick ) ), 0, path.Length - 1 )];
			// the clip's own steps and turn from its first frame on (the driver gets the trajectory's change a tick): where a clip starts is not one - the
			// pipes' start at 0.5 m up, the backwards ones turned half round, which threw her up, or round to the line again. The city's pipes begin
			// about 0.5 m over the floor, which is what PipeExitBottom goes down. OPEN: over the top of a pipe the 0.5 m stays in: the parapets there are
			// 0.16 m higher than the line's end, and without it she ends 0.23 m below that end; where the game gets it from is not found
			var start = path[0]; placed = railExitAt + Rotation.FromYaw( railExitYaw - start.Facing ) * new Vector3( p.X - start.X, p.Y - start.Y, p.Z - (rail == Rails.ExitTop ? 0 : start.Z) ) * Metre;
			yaw = railBlend is not null ? RailFacing( RailConnectT().Rotation ) : railExitYaw + p.Facing - start.Facing;
		}
		else if ( railDriver is not null && railSet is not null )
		{
			if ( railFollow is { } f && railSet != f )
			{
				// the follow driver takes over: its own start (t of its reference point, its clamp)
				railSet = f; RailDriverStart( f, here, len );
			}
			var s2 = railSet;
			// no spline driver at the tick and no node driver (a start's sequence after its own drivers): the last one goes on, the clip's rise along
			// the line (INFERRED)
			railT += rise / MathF.Max( 1e-3f, len ); railT = Math.Clamp( railT, railMin, MathF.Max( railMin, railMax ) );
			float axis2 = RailAxisYaw( s2 );
			if ( s2.AlignJoint && !s2.Into ) { railJ0 = railLine.At( railT ) + Rotation.FromYaw( axis2 ).Forward * s2.Offset * Metre; (placed, yaw) = RailAlign( s2, railLine.At( railT ), axis2, 1, s2.AlignRotation ); }
			else placed = railLine.At( railT ) + Rotation.FromYaw( axis2 ).Forward * s2.Offset * Metre - (s2.AlignJoint ? Rotation.FromYaw( yaw ) * RailConnect() : Vector3.Zero);
		}
		// the look follows the trajectory's own turn in steering modes 0 / 2 / 3 / 4 (feature +0xdfc; FAITH_MAP 2n): the top starts' mode 2, ticks 10..40
		if ( railSeq?.Steering.Any( w => railTick >= w.From && railTick <= w.To && w.What is "0" or "2" or "3" or "4" ) == true ) LookFollows( railYaw, yaw );
		railYaw = yaw; railYawTrail.Add( yaw ); if ( railYawTrail.Count > 4 ) railYawTrail.RemoveAt( 0 );
		// SplineSystem.Active.CannotMoveDir (0x142f17290, the normal's modes 1 / 4): Up (6) at the top clamp, Down (7) at the bottom
		bool cannotUp = railT + 1.5e-5f >= railMax, cannotDown = railMin >= railT - 1.5e-5f;
		bool moving = held.Move.WithZ( 0 ).Length > 0.01f, stickForward = held.Move.x > 0.5f;
		// SplineSystem.LadderPipe.ClimbUp / ClimbDown (kernel a0350800)
		float within = pipe ? 125 : 90;
		bool climbUp = (look > 360 - within || look < within) && held.Move.x > 0 && moving, climbDown = (held.Move.x < 0 && moving) || held.Duck;
		bool hasFloor = FloorBelow( placed ) <= 0.32f;
		var q = railSeq; float tick = railTick; bool ended = q is null || tick >= q.Ticks;
		// the climbs' branch points are single ticks (LadderExitRight 24 / LadderExitLeft 48 up; 44, 72, 100, 128 down): crossed since the last tick
		bool exitPoint = q is not null && (q.Crossed( "LadderExitLeft", before, tick ) || q.Crossed( "LadderExitRight", before, tick ) || q.Open( "LadderExitLeft", tick ) || q.Open( "LadderExitRight", tick ));
		railDebug = $"axis {railAxisShown:0} flip {railAxisFlip} rest {RailRest().Angles().yaw:0} ct {RailConnectT().Rotation.Angles().yaw:0}@{RailConnectT().Position.x / Metre:0.00},{RailConnectT().Position.y / Metre:0.00} drv {railSet?.AlignMode}{(railSet?.AlignRotation == true ? "R" : "")}{(railSet?.AlignJoint == true ? "J" : "")} | {rail} t {railT:0.00} [{railMin:0.00}..{railMax:0.00}] {q?.Name} {tick:0} up {climbUp} down {climbDown} cu {cannotUp} cd {cannotDown}";

		// the Ladder / Pipe Stateflow Node's ways out, all with !Hang.QuickTurn.IsActive
		// a pipe's first: round a corner by its pole IF Input.Jump in SwingCornerOut (the first ticks of its starts; CatalystFaith.CornerSwing.cs)
		if ( pipe && JumpPressed && q is not null && q.Open( "SwingCornerOut", tick ) && CornerSwing( here, Vector3.Zero, dt, null, "pipe" ) is { } round ) return round;
		if ( !hangQt )
		{
			if ( q is not null && (q.Open( "SplineClimbMoveout", tick ) || q.Open( "SplineClimbEndbranch", tick ) || (rail is Rails.ExitTop or Rails.ExitBottom && ended)) ) return LeaveRail( here, placed, yaw, dt, false );
			// SplineSystem.LadderPipe.CanRelease is a tag of the nodes, not of what they play (read 2026-12-25): every one of the ladder's and the pipe's but
			// the starts and the exits. (Asked of the sequence until then: Ctrl never let go.) Input.CrouchEnter is
			// the press: Ctrl or S held down takes her to the foot, but not off it
			if ( DuckPressed && cannotDown && FaithPoses.GameNode( RailNodeName() )?.States.Any( w => w.What == "SplineSystem.LadderPipe.CanRelease" ) == true ) return LeaveRail( here, placed, yaw, dt, true );
			if ( JumpPressed && !lookForward && railTick > 1 && rail is not (Rails.ExitTop or Rails.ExitBottom) ) { var jv = RailJump( here, dt, lookBack ); if ( jv is not null ) return jv.Value; }
		}

		switch ( rail )
		{
			case Rails.Start:
				if ( pipe )
				{
					if ( q.Open( "MoveOut", tick ) && climbUp && !cannotUp && BeginRailUp() ) break;
					if ( q.Open( "EndBranch", tick ) || ended || (q.Open( "MoveOut", tick ) && moving) ) RailIdle();
				}
				else
				{
					// LadderStart's ways: LadderUp (MoveOut), LadderDown IF HangDirectionForward (MoveOut), LadderIdle IF Input.IsSprinting (MoveOut;
					// on the keyboard sprinting unless Shift is held), LadderIdle (EndBranch)
					if ( q.Open( "MoveOut", tick ) && climbUp && !cannotUp && !lookBack && BeginRailUp() ) break;
					if ( q.Open( "MoveOut", tick ) && lookForward && climbDown && !cannotDown && BeginRailDown() ) break;
					if ( (q.Open( "MoveOut", tick ) && !held.Walk) || q.Open( "EndBranch", tick ) || ended ) RailIdle();
				}
				break;
			case Rails.Up:
				if ( cannotUp && climbUp && railLine.ExitAtEnd && BeginRailExit( true, placed, yaw ) ) break;   // every ladder of the game's has its ExitAtEnd
				if ( cannotUp && (pipe || !lookForward || !railLine.ExitAtEnd) ) { RailIdle(); break; }
				if ( !climbUp && (pipe || exitPoint) ) { RailIdle(); break; }
				if ( tick >= q.Ticks ) { railTick -= q.Ticks; railRise = RiseNow(); }   // the looping climb
				break;
			case Rails.Idle:
				RailIdleStep( look, dt );
				if ( hangQt || hangSwitching ) break;
				if ( pipe )
				{
					if ( !cannotUp && climbUp && BeginRailUp() ) break;
					if ( railTick > 1 && cannotUp && railLine.ExitAtEnd && climbUp && BeginRailExit( true, placed, yaw ) ) break;
					if ( railTick > 1 && (climbDown || held.Duck) && railLine.ExitAtStart && cannotDown && BeginRailExit( false, placed, yaw ) ) break;
				}
				else
				{
					if ( cannotUp && climbUp && railLine.ExitAtEnd && BeginRailExit( true, placed, yaw ) ) break;
					if ( held.Move.x < -0.5f && lookForward && climbDown && !cannotDown && BeginRailDown() ) break;
					if ( climbUp && !cannotUp && !lookBack && BeginRailUp() ) break;
					if ( (held.Duck || climbDown) && hasFloor && BeginRailExit( false, placed, yaw ) ) break;
				}
				break;
			case Rails.Down:
				if ( climbDown && hasFloor && BeginRailExit( false, placed, yaw ) ) break;
				if ( cannotDown || (!climbDown && (q.Open( "MoveOut", tick ) || exitPoint)) ) { RailIdle(); break; }
				if ( q.Crossed( "LoopOutBranch", before, tick ) || tick >= q.Ticks )
				{
					// back to its in-branch (LadderDown's own loop, the first of its ways at LoopOutBranch; LadderDownFast: see the file's head)
					railTick = q.BranchIns.FirstOrDefault( b => b.What == "LoopInBranch" )?.From ?? 0; railRise = RiseNow();
				}
				break;
			case Rails.DownFast:
				if ( climbDown && hasFloor && BeginRailExit( false, placed, yaw ) ) break;
				if ( !climbDown || cannotDown ) { RailIdle(); break; }
				if ( tick >= q.Ticks ) { railTick -= q.Ticks; railRise = RiseNow(); }
				break;
		}
		velocity = (placed - here) / Metre / MathF.Max( dt, 1e-4f ); LayerPlaced( here, placed );
		return (placed - here) / MathF.Max( dt, 1e-4f );
	}

	/// <summary>LadderUp / ClimbUp: LadderClimbUp_Chooser / PipeClimbUp_Chooser -> the (fast) sync-point blend space (Unlock.FastClimb* taken as
	/// unlocked, as the other unlocks), looping, over the hang yaw and the stick.</summary>
	bool BeginRailUp()
	{
		string name = railLine.Pipe ? "PipeFastUpSyncPointBlendSpace" : "LadderUpFastSyncPointBlendSpace";
		if ( FaithPoses.Space( name ) is not { } sp || FaithPoses.Sequence( sp.Master ) is not { } master ) { railNote = $"no climb ({name})"; return false; }
		var keep = railSeq; rail = Rails.Up; railSpace = sp; railBlend = null; railSeq = master; railTick = 0; railRise = RiseNow(); KeepRailDriver( keep ); Change( 10 ); railNote = $"{name} ({master.Name})";
		return true;
	}

	/// <summary>LadderDown: LadderClimbDownSlow_Blendspace (master LadderClimbDownSeq, looping from LoopOutBranch to LoopInBranch).</summary>
	bool BeginRailDown()
	{
		if ( FaithPoses.Line( "LadderClimbDownSlow_Blendspace" ) is not { } line || FaithPoses.Sequence( line.Master ) is not { } master ) return false;
		var keep = railSeq; rail = Rails.Down; railBlend = line; railSpace = null; railSeq = master; railTick = 0; railRise = RiseNow(); KeepRailDriver( keep ); Change( 10 ); railNote = master.Name;
		return true;
	}

	/// <summary>
	/// The idle on the line's clock: its layers (HangIdleLadder* / HangIdlePipe*Layer) play no sequence, so it has no tags (the ledge's
	/// HangIdle*Seq, which the line once borrowed, carries hand / foot IK switches, RenderForeground and five impact marks the line has not).
	/// </summary>
	static readonly FaithSequence LineIdleClock = new() { Name = "(line idle)", Ticks = 100 };

	/// <summary>
	/// HangWeight_Float_GameState: 0 from the HangIdle nodes' transitions into their switch nodes, then the pipe switches' own tag (HangIdlePipe
	/// SwitchHands*Seq.Camera0: Value 1 over ticks 25..37 along its curve, kept after: ResetOnLeave 0); the ladder switches have none.
	/// </summary>
	float HangWeight()
	{
		if ( railSeq is null ) return 0; float t = Shown( railTick ); float last = -1;
		foreach ( var f in railSeq.Floats ) if ( f.State == "HangWeight_Float_GameState" && t >= f.From ) last = MathF.Max( last, f.From );
		return last < 0 ? 0 : railSeq.FloatAt( "HangWeight_Float_GameState", MathF.Min( t, railSeq.Floats.Where( f => f.State == "HangWeight_Float_GameState" && f.From == last ).Max( f => f.To ) ) ) ?? 0;
	}

	/// <summary>
	/// A switch on the line's layer 1 (Ladder / PipeIdle(Right|Left)Switch_Controller): the idle pose of the side she switches from (Ladder / PipeIdle
	/// Pose*_BlendSpace at the hang yaw and the spring), over Faith_ArmsAndHead, weighted by HangWeight_Float_GameState - so the pipe switch's
	/// arms and head settle into the idle pose over its last ticks. Its blend (BlendMode 0, masked: 0x142b15bf0) is not read: lerp / slerp by
	/// the weight times the mask (INFERRED). Null when it does nothing.
	/// </summary>
	(FaithPoseSum Pose, float W, FaithAdditive.Mask Mask)? SwitchLayer()
	{
		if ( rail != Rails.Idle || !hangSwitching || railLine is null || FaithAdditive.ArmsAndHead is not { } mask ) return null;
		float w = HangWeight(); if ( w <= 1e-4f ) return null;
		string from = hangLeft ? "Right" : "Left"; string name = railLine.Pipe ? $"PipeIdlePose{from}_BlendSpace" : $"LadderIdlePose{from}_BlendSpace";
		if ( FaithPoses.Space( name ) is not { } sp || sp.At.Length == 0 || FaithPoses.Bones is not { } bones ) return null;
		switchPose ??= new FaithPoseSum( bones.Length ); if ( switchPose.Move.Length != bones.Length ) switchPose = new FaithPoseSum( bones.Length ); switchPose.Clear();
		var wt = sp.Weights( Math.Clamp( hangLookNow, 0, 360 ), Math.Clamp( aimSpring, -1, 1 ) ); float seconds = railTick / 60;
		for ( int i = 0; i < wt.Length; i++ ) if ( wt[i] > 1e-4f && sp.Clip[i] is { } cn && FaithPoses.Get( cn ) is { } c ) switchPose.Add( c, c.Length > 0 ? seconds % c.Length : 0, false, wt[i] );
		return switchPose.Weight > 0 ? (switchPose, w, mask) : null;
	}
	FaithPoseSum switchPose;

	/// <summary>The Faith.HangIdle flow on the line (its idles by the look: HangIdleRight when HangDirectionRight, else Left; its rows the line's).</summary>
	void RailIdle()
	{
		float look = HangLook(); hangLeft = !(look > 0 && look < 180); hangSwitching = false;
		if ( LineIdleClock is not { } idle ) return;
		var keep = railSeq; rail = Rails.Idle; railBlend = null; railSpace = null; railSeq = idle; railTick = 0; railRise = RiseNow(); KeepRailDriver( keep ); Change( 10 ); railNote = idle.Name;
		// the slide-down layer starts with the idle: its signal from the input as it is (INFERRED: the controller's first value not read), its clock at 0
		slideSig = Math.Clamp( held.Duck ? -1 : Math.Clamp( held.Move.x, -1, 1 ), -1, 0 ); slideTime = 0;
	}

	/// <summary>A new sequence with no spline driver of its own keeps the line's clamp and place (the driver held from the one before).</summary>
	void KeepRailDriver( FaithSequence before ) { if ( RailDriverAt( 0 ) is null && railDriver is not null ) railDriver = railDriver with { From = -1, To = -1 }; }

	/// <summary>
	/// The hang idle's look phases and hand switches on the line (kernel 9b6a0800, as on a ledge; CatalystFaith.Hang.cs). A switch is the line's
	/// switch controller's layer 0 (Ladder / PipeIdle(Right|Left)Switch_Controller: Ladder / PipeIdleSwitch*_BlendSpace, clips by the hang yaw at
	/// the master's tick); looking forward the idle changes sides without it (the Hangidle nodes' order, as on a ledge). The switch's masked
	/// layer 1 (the idle pose over Faith_ArmsAndHead by HangWeight_Float_GameState) is not built: blend masks, and that state's writer, not read.
	/// </summary>
	void RailIdleStep( float look, float dt )
	{
		bool rightToLeft = look / 225 > 1, leftToRight = (360 - look) / 225 > 1, lookForward = look > 315 || look < 45;
		float rightPhase = rightToLeft ? (hangBack ? 1 : 0) : look / 225, leftPhase = leftToRight ? (hangBack ? 1 : 0) : (360 - look) / 225;
		hangBack = look > 90 && look < 270;
		if ( hangSwitching && railTick >= railSeq.Ticks )
		{
			hangSwitching = false; railBlend = null; if ( LineIdleClock is { } idle ) { railSeq = idle; railTick = 0; Change( 10 ); railNote = idle.Name; }
		}
		else if ( !hangSwitching && !hangQt && (hangLeft ? leftToRight : rightToLeft) )
		{
			string kind = railLine.Pipe ? "Pipe" : "Ladder";
			var sl = lookForward ? null : FaithPoses.Line( kind + (hangLeft ? "IdleSwitchLeftToRight_BlendSpace" : "IdleSwitchRightToLeft_BlendSpace") );
			hangLeft = !hangLeft;
			if ( sl is not null && FaithPoses.Sequence( sl.Master ) is { } sw ) { hangSwitching = true; railBlend = sl; railSeq = sw; railTick = 0; Change( 10 ); railNote = $"{sw.Name} ({kind} switch)"; }
			else if ( LineIdleClock is { } idle ) { railBlend = null; railSeq = idle; railTick = 0; Change( 10 ); railNote = idle.Name + " (sides, no switch)"; }
		}
		hangPhase = Math.Clamp( hangLeft ? leftPhase : rightPhase, 0, 1 );
		if ( hangQt ) { hangQtTime += dt; if ( hangQtTime > 0.3f ) hangQt = false; }
		else if ( !hangSwitching && railTick > 0 && hangQtEnter > 0 ) BeginHangQuickTurn( look );
	}

	/// <summary>
	/// The exits: ladder top LadderClimbExitTopSeq; pipe top PipeTopExitBlendSpace (master PipeClimbExitTopSeq); bottom LadderExitBottomChooser /
	/// PipeExitBottomChooser by HangDirectionForward (LadderExitBottomSeq / ...BackwardsSeq, PipeExitBottom / PipeExitBottomHangBackwards).
	/// The two top exits and PipeExitBottom begin with a LedgeAlignDriver (tick 0; AlignJoint Connect, LedgePosition SplineSystem.Active.ExitPosition =
	/// the line's point plus the offset, LedgeNormal ClimbOrHang.Edge.Normal = the line's normal): Connect is put there and turned to the line at once,
	/// so she goes straight over the top (or down) wherever she looks. By her own facing she climbed off to the side, along the wall.
	/// </summary>
	bool BeginRailExit( bool top, Vector3 placed, float yaw )
	{
		bool pipe = railLine.Pipe; float look = HangLook(); bool forward = look > 315 || look < 45;
		string name = top ? (pipe ? "PipeClimbExitTopSeq" : "LadderClimbExitTopSeq") : pipe ? (forward ? "PipeExitBottom" : "PipeExitBottomHangBackwards") : (forward ? "LadderExitBottomSeq" : "LadderExitBottomBackwardsSeq");
		if ( FaithPoses.Sequence( name ) is not { } q ) { railNote = $"no exit ({name})"; return false; }
		var point = railSet is { AlignJoint: true, Into: false } ? railJ0 : placed;   // where the line's own driver held Connect
		rail = top ? Rails.ExitTop : Rails.ExitBottom; railBlend = top && pipe ? FaithPoses.Line( "PipeTopExitBlendSpace" ) : null; railSpace = null;
		railSeq = q; railTick = 0; railDriver = null; railSet = null; railRise = RiseNow(); railExitAt = placed; railExitYaw = yaw; Change( 10 ); railNote = name;
		if ( top || pipe && forward ) { var ct = ConnectModelT( q, 0 ); railExitYaw = RailFacing( ct.Rotation ); railExitAt = point - Rotation.FromYaw( railExitYaw ) * ct.Position; }
		return true;
	}

	/// <summary>JumpFromSplineOrHang (Jump & !HangDirectionForward): the hang's jump off (JumpFromSplineDatabase, CurrentMove 11).</summary>
	Vector3? RailJump( Vector3 here, float dt, bool lookBack )
	{
		var t = FaithPoses.Table( "MovementSystem.JumpFromSplineDatabase" );
		string pick = t?.PickGame( n => n switch
		{
			"MovementSystem.CurrentMove" => 11, "Input.Back" => held.Move.x < -0.5f ? 1 : 0, "Hang.QuickTurn.IsLeft" => hangLeft ? 1 : 0, "HangDirectionBack" => lookBack ? 1 : 0, _ => 0,
		} );
		var setting = FaithDrivers.Falls.GetValueOrDefault( "HangAndPipeJumpDriver" );
		if ( setting is null || FaithPoses.Sequence( pick ) is not { } q ) { railNote = $"no jump off ({pick ?? "none"})"; return null; }
		EndRail();
		var ahead = Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward;
		airborne = true; arc = FaithArc.Begin( setting, F( here / Metre ), F( Vector3.Zero ), F( ahead ), FaithDrivers.Gravity ); meant = null;
		jumpStart = here; jumpStartZ = here.z; hasJumped = true; rollTaps = 0; seq = null; falls = false; airTick = 0; fallX = 0;
		airSeq = q; Change( 15 ); shows = Shows.Air; node = -1; railNote = q.Name;
		Controller.PreventGrounding( 0.2f );
		arc.Time += dt; var to = S( arc.At( arc.Time ) ) * Metre; meant = to;
		return (to - here) / dt;
	}

	/// <summary>Off the line: to the Locomotion node at the exits' SplineClimbMoveout / Endbranch, or into the Fall node (Ctrl at the foot, CanRelease).</summary>
	Vector3 LeaveRail( Vector3 here, Vector3 placed, float yaw, float dt, bool fall )
	{
		EndRail();
		if ( fall ) { jumpStart = here; jumpStartZ = here.z; hasJumped = false; var v = FallFrom( here + hangN * 0.05f * Metre, Vector3.Zero, dt ); falls = true; railNote = "release"; return v; }
		airborne = false; shows = Shows.Stand; Change( 15 ); seq = null; railNote = "off"; Controller.EyeAngles = Controller.EyeAngles.WithYaw( Controller.EyeAngles.yaw );
		return (placed - here) / MathF.Max( dt, 1e-4f );
	}

	void EndRail() { rail = Rails.None; railLine = null; railSeq = null; railBlend = null; railSpace = null; railDriver = null; railSet = null; railFollow = null; hangSwitching = false; hangQt = false; currentMove = 0; }

	/// <summary>
	/// The line's idle pose (HangIdle(Ladder|Pipe)(Right|Left)Layer, layer 0; splines/ladder_pipe_idles.txt): a ladder's Faith.LadderIdle(Right|Left)
	/// flow - LadderIdlePose*_BlendSpace, LadderSlidePose*_BlendSpace while SplineSystem.LadderPipe.Climb.IsClimbingDown ((Input.CrouchHold ? -1 :
	/// Input.MagnitudeUpDown) &lt; 0; kernel rules) - or a pipe's PipeIdlePose*_BlendSpace, over the hang yaw and Character.AimPitch.SpringFloat.
	/// These spaces have no master: each clip on its own clock, looping (INFERRED: the clip controllers' init params not read). Their layers 1 and 2
	/// (HangIdle*AddBlendSpace additive over Faith_ArmsAndHead; SlideDownBlendSpace over FaithTrajectoryTranslation) are not built: the additive
	/// combine and the blend masks are not read.
	/// </summary>
	(FaithPoses.Clip Clip, float Time, float W)[] RailIdlePose()
	{
		if ( railLine is null ) return Array.Empty<(FaithPoses.Clip, float, float)>();
		string side = hangLeft ? "Left" : "Right"; bool slideDown = !railLine.Pipe && (held.Duck || held.Move.x < 0);
		string name = railLine.Pipe ? $"PipeIdlePose{side}_BlendSpace" : slideDown ? $"LadderSlidePose{side}_BlendSpace" : $"LadderIdlePose{side}_BlendSpace";
		if ( slideDown != railSlidePose ) { railSlidePose = slideDown; Change( 10 ); }   // Default Node <-> LadderSlideDown*: BlendCurve
		if ( FaithPoses.Space( name ) is not { } sp || sp.At.Length == 0 ) return Array.Empty<(FaithPoses.Clip, float, float)>();
		var w = sp.Weights( Math.Clamp( hangLookNow, 0, 360 ), Math.Clamp( aimSpring, -1, 1 ) ); float seconds = railTick / 60;
		var list = new List<(FaithPoses.Clip, float, float)>();
		for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 1e-4f && sp.Clip[i] is { } cn && FaithPoses.Get( cn ) is { } c ) list.Add( (c, c.Length > 0 ? seconds % c.Length : 0, w[i]) );
		railIdleNote = name + ": " + string.Join( " ", list.Select( x => $"{x.Item1.Name}:{x.Item3:0.00}({x.Item1.Frames.Length}f)" ) );
		return list.ToArray();
	}
	bool railSlidePose; string railIdleNote = "-";

	/// <summary>Her pose on the line: a signal blend space's clips at the master's phase by the hang yaw, a climb's items, the idle's pose, or the sequence.</summary>
	void RailPose()
	{
		if ( rail == Rails.Idle && !hangSwitching && RailIdlePose() is { Length: > 0 } idle ) { foreach ( var (c, time, w) in idle ) target.Add( c, time, false, w ); }
		else if ( railBlend is not null )
		{
			var w = railBlend.Weights( HangLook() );
			for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 0 && FaithPoses.Get( railBlend.Sequence[i] ) is { } c ) target.Add( c, RailPhase() * c.Length, false, w[i] );
		}
		else if ( railSpace is not null )
		{
			var w = railSpace.Weights( HangLook(), Math.Clamp( held.Move.WithZ( 0 ).Length, 0, 1 ) );
			for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 0 && railSpace.Clip[i] is { } cn && FaithPoses.Get( cn ) is { } c ) target.Add( c, RailPhase() * c.Length, false, w[i] );
		}
		else if ( railSeq is not null ) AddSequence( railSeq, rail == Rails.Idle && !hangSwitching ? hangPhase * railSeq.Ticks : Shown( railTick ), 1 );
	}
}
