using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Climbing from ledge to ledge while hanging, from the game's code and data (traced 2026-12-20; C:\FrostbitePort\reference\faith_map\
// FAITH_MAP.md "CLIMBING ANALYSIS"), as our own code after what the game does:
// - the climbing analysis (Query.AnalyzeClimbing, AnalyzeClimbingQueryFilterAsset; setup 0x142edbf70, analysis 0x142f02660): from 0.3 m out
//   of the wall behind the Connect joint, only while she looks within 90 deg of the wall (Character.AimForward180) or jumps: stick up ->
//   0x142efa570, up with jump -> 0x142efa740, down -> 0x142ef9e00, jump alone -> 0x142efa740; a search (0x142f3b690) raises the probe by
//   `lift` and stacks six bands from it to `span` (+0.02 m at the top), two columns 0.12 m either side swept 1 m into the wall (analyzer
//   +0x90 = 1), the ledge refine; the vault check (+0x9c) only in the heave search; the found ledge measured (0x142ef7fe0) from the unraised
//   origin projected on its face: v along its top's normal (ClimbSystem.Ledge.VerticalDistance), h along its edge. Up: lift 0.19, span 0.51,
//   kept when |(v, h)| <= 0.67, |v| >= 0.16, a hangable ledge of the kinds 2 / 6 / 8 / 9 / 10; else the heave search (lift -0.03, span 0.54,
//   vault check) kept when within 0.67 and a VaultLedge (6). Up with jump: lift 0.67, span 0.67, kept when hangable and 0.61..1.31 away,
//   else as up. Down: lift -0.67, span 0.48, kept as the first up search. Nothing kept: Type 0, CanHang 0.
// - ClimbSystem.IsClimbableLedge = Type 2 / 6 / 10, IsAllowedToHeaveUp = Type 6 / 10 and CanHeave (kernel a0350800).
// - the nodes (Faith.Hang): Hangidle -> HangClimbUpStart (stick forward; entry IsClimbableLedge & !HangDirectionBack & !IsAllowedToHeaveUp)
//   plays HangClimb64UpStartSeq (ClimbUpHandInteger := 1; Connect held on the ledge, ClimbAlignToHangIdle), at its EndBranch back to the idle
//   when the ledge is gone or the stick and jump are let go, else HangClimbUp; Hangidle -> HangClimbUp on Jump (the same entry). HangClimbUp:
//   the chooser by ClimbUpHandInteger (PamIntegerChooserPolicy 0x142f394d0: entry = value % 2, value += 1) -> HangClimbUpLeft / Right
//   database by VerticalDistance (0..0.65 HangClimb64Up*, 0.65..1.28 HangClimb128Up*) -> a blend space over VerticalDistance (0.32..0.64)
//   and the stick's magnitude (0..1) of sequences synced to the master's length; the IntoLedgeAlign driver ClimbUpDownPastIntoAlignToLedge
//   (TransferFromActiveLedge) moves Connect from the active ledge to the found one by ClimbSystem.Ledge.AlignmentWeight (the clips' float
//   curves, never decreasing: AllowWeightDecreasing 0). At its EndBranch again while the stick is forward (MoveOut too), else
//   HangClimbUpStopNode (HangClimbUpStopDatabase by ClimbUpHandInteger) -> Hangidle. Hangidle -> HangClimbDown (stick back & IsClimbableLedge &
//   !HasFloor & !HangDirectionBack): the same chooser on HangClimbDownLeft / Right (VerticalDistance -0.32..-0.64), again while back is held.
// - The Hang node: HangHeaveUp needs ClimbSystem.IsAllowedToHeaveUp & HangDirectionForward; HangDrop on back needs SafeLandingHeight (a floor
//   under 4 m below her) and !ClimbSystem.CanHang.
// Stand-ins (GAPS.md): the analysis's shape query (0x142f12190 / 0x142ee56f0) and the surface flags are not run; corners (0x142ef9f00) are
// not built; the frame is the hang's ledge frame (the code builds it from the Connect joint with a fixed turn not decoded); the sync points
// are read as a straight phase (two sync points: start and end); the analysis runs while she hangs (MovementSystem.EnableAnalyzeClimbing's
// setter is not traced); the hand IK's active ledge moves to the new one when the align weight reaches 1 (the active-ledge copy step is not
// traced); HangClimbUpStopNode has no driver: Connect is kept on the ledge as in the idle; the parent node's ways out are tried before the
// child flow's (their order is not traced); Input.Jump.Buffered is a press this update.
public sealed partial class CatalystFaithMode
{
	struct ClimbFind { public int Type; public Vector3 Position, Normal, TopNormal; public bool CanHang, CanHeave, HangFree; public float V, H; public Behind Behind; public GameObject Thing; public Collider Shape; }
	ClimbFind climb;                       // ClimbSystem.Obstacle.* this update
	int climbHand;                         // ClimbUpHandInteger
	FaithBlendSpace climbSpace; FaithSequence climbMaster; float climbX, climbY, climbW;
	Vector3 climbFromL, climbFromN, climbToL, climbToN; bool climbMoved, climbToFree;
	string climbNote = "-", climbEnd = "-", lastColumns = "-";

	bool IsClimbableLedge => climb.Type is 2 or 6 or 10;
	bool IsAllowedToHeaveUp => climb.Type is 6 or 10 && climb.CanHeave;
	static bool ClimbKind( int t ) => t is 2 or 6 or 8 or 9 or 10;   // 0x744
	static float ClimbDistance( ClimbFind f ) => MathF.Sqrt( f.V * f.V + f.H * f.H );

	/// <summary>One search (0x142f3b690): the probe raised by lift, six bands to span, the ledge refine; the vault check on request.</summary>
	ClimbFind ClimbSearch( Vector3 connect, Vector3 normal, float lift, float span, bool vaultCheck, Vector3 here )
	{
		var n = normal.WithZ( 0 ); if ( n.Length < 1e-3f ) return default; n = n.Normal;
		var p = connect + n * 0.3f * Metre;
		return ClimbSearchFrom( p, Rotation.FromYaw( YawOf( -n ) ), lift, span, vaultCheck, here, p );
	}

	/// <summary>The search from an analyzer origin o (0.3 m out of the wall) facing `into`; measured (0x142ef7fe0) from p.</summary>
	ClimbFind ClimbSearchFrom( Vector3 o, Rotation into, float lift, float span, bool vaultCheck, Vector3 here, Vector3 p )
	{
		var origin = o + Vector3.Up * lift * Metre;
		var h = new float[7]; for ( int i = 0; i <= 5; i++ ) h[i] = span * i / 5; h[6] = span + 0.02f;
		var a1 = Column( origin + into.Left * 0.12f * Metre, into, h, origin, 1f );
		var b1 = Column( origin - into.Left * 0.12f * Metre, into, h, origin, 1f );
		lastColumns = $"{a1.Type}/{b1.Type} n {a1.Normal.x:0.00},{a1.Normal.y:0.00} {b1.Normal.x:0.00},{b1.Normal.y:0.00}";
		Obstacle pick;
		// both columns ledges that pair up: their midpoint and average normal; one column alone stores nothing (0x142f12e10, as the analysis)
		if ( a1.Type == ObstacleLedge && b1.Type == ObstacleLedge && Vector3.Dot( a1.Normal, b1.Normal ) > 0.92f ) { pick = b1; pick.Position = (a1.Position + b1.Position) * 0.5f; pick.Normal = (a1.Normal + b1.Normal).Normal; }
		else pick = new Obstacle { Type = a1.Type == ObstacleLedge || b1.Type == ObstacleLedge ? ObstacleNone : Math.Max( 0, Math.Max( a1.Type, b1.Type ) ) };
		// the free-climb query (0x142f12190, centre span / 2 up and 0.3 m in, radius span / 2) replaces what the columns found
		if ( SplineLedge( origin + Vector3.Up * span * 0.5f * Metre + into.Forward * 0.3f * Metre, span * 0.5f, o, here ) is { } sl ) pick = sl;
		if ( pick.Type != ObstacleLedge ) return new ClimbFind { Type = pick.Type };
		var f = new ClimbFind();
		bool canHang = true; var top = Vector3.Up;
		if ( !pick.Spline && !LedgeTop( ref pick, origin, pick.GapLo, pick.GapHi, out canHang, out top ) ) return f;
		f.Type = ObstacleLedge; f.Position = pick.Position; f.Normal = pick.Normal; f.TopNormal = top; f.Thing = pick.Thing; f.Shape = pick.Shape;
		f.CanHang = canHang && FindHang( pick.Position, pick.Normal, out f.HangFree );   // FindHangPosition after the top check
		if ( vaultCheck )
		{
			var down = Scene.Trace.Ray( here + Vector3.Up * 0.1f * Metre, here + Vector3.Down * 20 * Metre ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
			var b = BehindCheck( pick, top, canHang, into, here, Vector3.Zero, down.Hit ? down.HitPosition.z : here.z - 20 * Metre ); f.Behind = b;
			if ( b.CanVault ) { f.Type = 6; f.CanHeave = true; }
		}
		// 0x142ef7fe0: from p projected on the found face, v along its top's normal and h along its edge (both 0 when it cannot be hung from)
		if ( f.CanHang )
		{
			var nn = f.Normal.Normal; var u = f.TopNormal.Normal; var pp = p - nn * Vector3.Dot( p - f.Position, nn ); var d = (f.Position - pp) / Metre;
			f.V = Vector3.Dot( d, u ); f.H = Vector3.Dot( d, Vector3.Cross( nn, u ).Normal );
		}
		// last, what an exclusion volume there switches off, and barbed wire (0x142f3b690; the things' own flags do not count in this search)
		int excluded = PamMovementExclusionEntity.At( Scene, f.Position );
		if ( pick.Barbed || (excluded & PamMovementExclusionEntity.Vault) != 0 ) f.Behind.CanVault = false;
		if ( pick.Barbed || (excluded & PamMovementExclusionEntity.HeaveUp) != 0 ) f.CanHeave = false;
		if ( pick.Barbed || (excluded & PamMovementExclusionEntity.Hang) != 0 ) f.CanHang = false;
		return f;
	}

	ClimbFind ClimbUp( Vector3 c, Vector3 n, Vector3 here )
	{
		var r = ClimbSearch( c, n, 0.19f, 0.51f, false, here );
		if ( ClimbDistance( r ) <= 0.67f && MathF.Abs( r.V ) >= 0.16f && ClimbKind( r.Type ) && r.CanHang ) return r;
		var h = ClimbSearch( c, n, -0.03f, 0.54f, true, here );
		return ClimbDistance( h ) <= 0.67f && ClimbKind( h.Type ) && h.Type == 6 ? h : default;
	}

	ClimbFind ClimbUpJump( Vector3 c, Vector3 n, Vector3 here )
	{
		var r = ClimbSearch( c, n, 0.67f, 0.67f, false, here ); float d = ClimbDistance( r );
		if ( r.CanHang && ClimbKind( r.Type ) && d <= 1.28f + 0.03f && d >= 0.64f - 0.03f ) return r;
		return ClimbUp( c, n, here );
	}

	ClimbFind ClimbDown( Vector3 c, Vector3 n, Vector3 here )
	{
		var r = ClimbSearch( c, n, -0.67f, 0.48f, false, here );
		return ClimbDistance( r ) <= 0.67f && MathF.Abs( r.V ) >= 0.16f && ClimbKind( r.Type ) && r.CanHang ? r : default;
	}

	/// <summary>The analysis's dispatch (0x142f02660) from the Connect joint's ledge: its result is ClimbSystem.Obstacle.* this update.</summary>
	void ClimbAnalysis( Vector3 connect, Vector3 normal, Vector3 here )
	{
		bool up = held.Move.x > 0.5f, down = held.Move.x < -0.5f, jump = JumpPressed;
		bool aimForward = MathF.Abs( Wrap( Controller.EyeAngles.yaw - YawOf( -normal.WithZ( 0 ) ) ) ) < 90;
		climb = default;
		if ( !(aimForward || jump) ) return;
		if ( up ) climb = jump ? ClimbUpJump( connect, normal, here ) : ClimbUp( connect, normal, here );
		else if ( down ) climb = ClimbDown( connect, normal, here );
		else if ( (held.Move.y > 0.5f || held.Move.y < -0.5f) && shimmyBlocked ) climb = ClimbSide( connect, normal, here, held.Move.y > 0.5f );
		else if ( jump ) climb = ClimbUpJump( connect, normal, here );
		climbNote = $"type {climb.Type} v {climb.V:0.00} h {climb.H:0.00} hang {climb.CanHang} heave {climb.CanHeave}";
	}

	/// <summary>
	/// The free-climb query (0x142f12190 / 0x142f13980): the nearest FreeClimb line within `radius` (metres) of `centre`, its point kept 0.32 m
	/// from the line's ends (a line shorter than that: its middle), seen from her chest (her root 1.5 m up; a ray here, the game's layer-14
	/// query shape not read), a Ledge there whose normal is level, across the line and toward `side`. Curved lines' checks (0.357) not ported.
	/// </summary>
	Obstacle? SplineLedge( Vector3 centre, float radius, Vector3 side, Vector3 here )
	{
		if ( CatalystFreeClimb.Nearest( centre, radius * Metre ) is not { } hit ) return null;
		var ab = hit.B - hit.A; float len = ab.Length / Metre; if ( len < 1e-3f ) return null;
		float lo = 0.32f / len, hi = 1 - lo; float t = lo > hi ? 0.5f : Math.Clamp( hit.T, lo, hi ); var point = hit.A + ab * t;
		var chest = here + Vector3.Up * 1.5f * Metre;
		var los = Scene.Trace.Ray( chest, point ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		if ( los.Hit && los.Distance < (point - chest).Length - 0.05f * Metre ) return null;
		var dir = ab.WithZ( 0 ); if ( dir.Length < 1e-3f ) return null; dir = dir.Normal;
		var n = Vector3.Cross( Vector3.Up, dir ).Normal; if ( Vector3.Dot( side - point, n ) < 0 ) n = -n;
		return new Obstacle { Type = ObstacleLedge, Position = point, Normal = n, Spline = true };
	}

	/// <summary>MovementSystem.HasFloor (kernel a0350800): a floor within 0.32 m under her; SafeLandingHeight: under 4 m.</summary>
	float FloorBelow( Vector3 here )
	{
		var tr = Scene.Trace.Ray( here + Vector3.Up * 0.1f * Metre, here + Vector3.Down * 20 * Metre ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		return tr.Hit ? (here.z - tr.HitPosition.z) / Metre : float.MaxValue;
	}

	/// <summary>HangClimbUpStart: HangClimb64UpStartSeq, ClimbUpHandInteger := 1 (its tag at tick 0), Connect held on the ledge.</summary>
	bool BeginClimbStart()
	{
		if ( FaithPoses.Sequence( "HangClimb64UpStartSeq" ) is not { } q ) return false;
		hang = Hangs.ClimbStart; hangSeq = q; hangTick = 0; climbHand = q.IntSets.FirstOrDefault( s => s.State == "ClimbUpHandInteger" ) is { State: not null } set ? set.Value : 1;
		hangYawShown = YawOf( -hangN ); Change( 10 ); hangNote = q.Name;
		return true;
	}

	/// <summary>HangClimbUp / HangClimbDown: the chooser's entry by ClimbUpHandInteger (then + 1), its blend space, the ledge to align to.</summary>
	bool BeginClimb( bool down )
	{
		int entry = ((climbHand % 2) + 2) % 2; climbHand = (climbHand + 1) % 2;
		string name;
		if ( down ) name = entry == 0 ? "HangClimbDownLeft" : "HangClimbDownRight";
		else
		{
			var db = FaithPoses.Table( entry == 0 ? "HangClimbUpLeftDatabase" : "HangClimbUpRightDatabase" );
			name = db?.PickGame( n => n == "ClimbSystem.Ledge.VerticalDistance" ? climb.V : 0 );
		}
		if ( name is null || FaithPoses.Space( name ) is not { } space || FaithPoses.Sequence( space.Master ) is not { } master ) { climbNote = $"no climb ({name ?? "none"})"; return false; }
		hang = down ? Hangs.ClimbDown : Hangs.ClimbUp; climbSpace = space; climbMaster = master; hangSeq = master; hangTick = 0; climbW = 0; climbMoved = false;
		float lo = MathF.Min( space.XMin, space.XMax ), hi = MathF.Max( space.XMin, space.XMax );
		climbX = Math.Clamp( climb.V, lo, hi ); climbY = Math.Clamp( held.Move.WithZ( 0 ).Length, 0, 1 );
		climbFromL = hangL; climbFromN = hangN; climbToL = climb.Position; climbToN = climb.Normal.WithZ( 0 ).Normal; climbToFree = climb.HangFree; LayerHolds( Holding.NextLedge, climb.Thing, climb.Shape );
		Change( 10 ); hangNote = $"{space.Name} ({master.Name}) v {climb.V:0.00}";
		return true;
	}

	/// <summary>HangClimbUpStopNode: HangClimbUpStopDatabase by ClimbUpHandInteger; Connect kept on the ledge (no driver).</summary>
	bool BeginClimbStop()
	{
		var db = FaithPoses.Table( "HangClimbUpStopDatabase" ); var pick = db?.PickGame( n => n == "ClimbUpHandInteger" ? climbHand : 0 );
		if ( FaithPoses.Sequence( pick ) is not { } q ) return false;
		hang = Hangs.ClimbStop; hangSeq = q; hangTick = 0; hangYawShown = YawOf( -hangN ); Change( 10 ); hangNote = q.Name;
		return true;
	}

	/// <summary>Back to the hang idle (Hangidle's start by the look).</summary>
	void ClimbToIdle( Vector3 here )
	{
		float look = HangLook(); hangLeft = !(look > 0 && look < 180); hangSwitching = false;
		if ( FaithPoses.Sequence( hangLeft ? "HangIdleLeftSeq" : "HangIdleRightSeq" ) is { } idle ) { hang = Hangs.Idle; hangSeq = idle; hangTick = 0; Change( 10 ); hangNote = idle.Name; hangRest = here; }
	}

	/// <summary>The items of the climb's blend space at the master's phase with their weights (for the pose and for Connect).</summary>
	(FaithSequence Seq, float Tick, float W)[] ClimbItems()
	{
		if ( climbSpace is null || climbMaster is null ) return Array.Empty<(FaithSequence, float, float)>();
		var w = climbSpace.Weights( climbX, climbY ); float phase = Math.Clamp( Shown( hangTick, hang == Hangs.CornerIn ? cornerRate : 1 ) / MathF.Max( 1, climbMaster.Ticks ), 0, 1 );
		return Enumerable.Range( 0, w.Length ).Where( i => w[i] > 0 && climbSpace.Sequence[i] is not null && FaithPoses.Sequence( climbSpace.Sequence[i] ) is not null )
			.Select( i => { var s = FaithPoses.Sequence( climbSpace.Sequence[i] ); return (s, phase * s.Ticks, w[i]); } ).ToArray();
	}

	/// <summary>A climbing tick: where she is placed, and the ways on (the chain, the stop, the idle).</summary>
	Vector3 ClimbStep( Vector3 here, float dt, out float yaw )
	{
		bool forward = held.Move.x > 0.5f, back = held.Move.x < -0.5f; float look = HangLook(); bool lookBack = look > 90 && look < 270;
		var q = hangSeq; yaw = YawOf( -hangN );
		if ( hang is Hangs.ClimbStart or Hangs.ClimbStop )
		{
			ClimbAnalysis( hangL, hangN, here );
			var ct = ConnectModel( q, Math.Min( Shown( hangTick ), q.Ticks ) ); yaw = BlendedYaw( yaw ); var to = hangL - Rotation.FromYaw( yaw ) * Blended( ct );
			bool end = hangTick >= q.Ticks || q.Open( "EndBranch", hangTick );
			if ( end && hang == Hangs.ClimbStart )
			{
				if ( !IsClimbableLedge || (!forward && !held.Jump) || lookBack || IsAllowedToHeaveUp || !BeginClimb( false ) ) ClimbToIdle( to );
			}
			else if ( end ) ClimbToIdle( to );
			return to;
		}
		// HangClimbUp / Down: the align weight from the master's curves, never going back; Connect from the active ledge to the found one
		float w = climbMaster.FloatAt( "ClimbSystem.Ledge.AlignmentWeight", Shown( hangTick ) ) ?? (climbW > 0 ? 1 : 0); climbW = MathF.Max( climbW, Math.Clamp( w, 0, 1 ) );
		var L = Vector3.Lerp( climbFromL, climbToL, climbW ); float fromYaw = YawOf( -climbFromN ), toYaw = YawOf( -climbToN ); yaw = fromYaw + Wrap( toYaw - fromYaw ) * climbW;
		var N = Rotation.FromYaw( yaw ).Backward;
		if ( climbW >= 1 && !climbMoved ) { hangL = climbToL; hangN = climbToN; hangFree = climbToFree; climbMoved = true; LayerReached(); }   // the hands' active ledge (INFERRED: when the align completes)
		climbY = Math.Clamp( held.Move.WithZ( 0 ).Length, 0, 1 );
		var items = ClimbItems(); var connect = Vector3.Zero; float sum = 0;
		foreach ( var (s, t, iw) in items ) { connect += ConnectModel( s, t ) * iw; sum += iw; }
		if ( sum > 0 ) connect /= sum;
		yaw = BlendedYaw( yaw ); var placed = L - Rotation.FromYaw( yaw ) * Blended( connect );
		ClimbAnalysis( L, N, here );
		bool atEnd = hangTick >= climbMaster.Ticks || climbMaster.Open( "EndBranch", hangTick );
		bool moveOut = climbMaster.Open( "MoveOut", hangTick );
		if ( atEnd || moveOut )
		{
			if ( !climbMoved ) { hangL = climbToL; hangN = climbToN; hangFree = climbToFree; climbMoved = true; LayerReached(); }
			climbEnd = $"{(atEnd ? "end" : "moveout")} t {hangTick:0.0}/{climbMaster.Ticks:0} w {climbW:0.00} fwd {forward} back {lookBack} {climbNote}";
			if ( hang == Hangs.ClimbUp )
			{
				// again while the stick is forward (EndBranch, MoveOut), the entry holding; else the stop (EndBranch)
				if ( forward && IsClimbableLedge && !lookBack && !IsAllowedToHeaveUp && BeginClimb( false ) ) return placed;
				if ( atEnd && !BeginClimbStop() ) ClimbToIdle( placed );
			}
			else if ( atEnd )
			{
				if ( back && IsClimbableLedge && !lookBack && FloorBelow( here ) >= 0.32f && BeginClimb( true ) ) return placed;
				ClimbToIdle( placed );
			}
		}
		return placed;
	}
}
