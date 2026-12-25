using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Hanging: where she can hang and whether she hangs free (FindHangPosition), round corners and past gaps along a ledge, from the game's code
// and data (traced 2026-12-20 night; C:\FrostbitePort\reference\faith_map\FAITH_MAP.md 2h), as our own code after what the game does:
// - FindHangPosition (0x142ee1e00 builds it, 0x142f25b50 runs it, 0x142f129c0 reads it), after the ledge top allows hanging: C = the ledge
//   point + 0.46 m out along its flattened normal; (1) a 0.3 m sphere from 0.3 m under C down 1.2 m: any hit, she cannot hang (room under her
//   body); (2) her body (a 0.3 m capsule, 0.9 m either side of its middle) from 0.9 m under C toward the wall 0.46 m: a hit more than 0.16 m
//   in front of the ledge's face plane, she cannot hang; (3) a box 0.32 m along the edge, 0.3 m tall, 0.08 m deep, from 0.95 m under C and
//   0.04 m nearer the wall, toward it 0.48 m: no hit = ClimbSystem / MovementSystem.HangFree (no wall under her).
// - the sideways search of the climbing analysis (0x142ef9f00, stick left or right while ClimbSystem.IsBlocked): her body (a 0.15 m
//   capsule, 0.9 m either side) from 0.9 m under the analyzer's origin along the way she goes, 1.62 m: a wall within 0.35 m (its distance
//   less 0.15) is an inside corner - the search (lift -0.19, span 0.38) from that wall's face turned to face it, Ledge -> InsideCornerLedge
//   (9), kept when |v| <= 0.16; else the search 0.58 m along (lift -0.13, span 0.35) kept when |(v, h)| <= 1.03 and |h| >= 0.13 (a ledge past
//   a gap: HangClimbPastObstacle); else her body from there 0.9 m down toward the wall 0.62 m: no wall = an outside corner - the search
//   (lift -0.19, span 0.38) from the end of that sweep 0.04 m further along, turned to face back the way she came, Ledge -> AroundCornerLedge
//   (8), kept when |v| <= 0.16; all hangable and of the kinds 2 / 6 / 8 / 9 / 10, measured from the unmoved origin.
// - the nodes: HangClimbLeft / Right (and their fast ones, and Hangidle) -> HangCornerInside* (stick & InsideCornerLedge & AllowHangClimbLeftRight;
//   a blend space over Input.MagnitudeLeftRight and HangFreeFloat; master HangCornerInside*Seq), HangCornerOutside*Slow / Fast (stick &
//   AroundCornerLedge & AllowHangClimbLeftRight; HangFreeFloat picks the wall's or the free blend, each over ClimbSystem.HangYawDegreesFloat,
//   which the node locks: LockHangYawDegreesFloat), HangClimbPastObstacle* (stick & IsClimbableLedge & IsBlocked & !HangDirectionBack; the
//   climb's blend space, hang-free or not); the corners' driver ClimbCornerAlignToLedge and the past one's ClimbUpDownPast are IntoLedgeAlign
//   from the active ledge to ClimbSystem.Obstacle by ClimbSystem.Ledge.AlignmentWeight; the corners reset ClimbSystem.IsBlocked. At their
//   EndBranch: on along the ledge while the stick is held (the fast climb unless walking), else Hangidle.
// - HangFreeFloat (kernel 9b6a0800): toward HangFree by 1/0.5 a second, 0..1.
// Stand-ins (GAPS.md): the capsule's size (0.9 read as half its whole height) and the box's axes (along the edge, up, along the normal) are
// read from the shapes' setup, not the shape code; the shape query (0x142f12190) that follows a failed side search is not run; the
// past-obstacle climb plays its blend space's master (the aim clips, over the look, are not blended - as the shimmy).
public sealed partial class CatalystFaithMode
{
	bool hangFree; float hangFreeFloat;            // ClimbSystem.HangFree (the active hang), HangFreeFloat
	bool moveHangFree;                             // MovementSystem.HangFree (the obstacle analysis, for the grab)
	FaithSequenceLine cornerLine; float cornerYaw;  // an outside corner's clip line and its locked look
	bool cornerFast; string sideNote = "-"; float cornerRate = 1, cornerYawWas;   // the inside corner's clock rate (its blend's length); the corner's yaw last step

	/// <summary>FindHangPosition: whether she can hang below the ledge (P its point, n its face normal) and whether she would hang free.</summary>
	bool FindHang( Vector3 P, Vector3 n, out bool free )
	{
		free = false; var nf = n.WithZ( 0 ); if ( nf.Length < 1e-3f ) return false; nf = nf.Normal;
		var C = P + nf * 0.46f * Metre;
		SceneTrace Clear( SceneTrace t ) => t.IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" );
		// the shapes 1 cm smaller (INFERRED: a shape that only touches - the inside corner's hang spot is exactly 0.3 m from the wall it turns
		// from - counts as a hit in s&box; Havok keeps its shapes' 1 cm convex radius, FAITH_MAP / memory "Havok physics data")
		const float skin = 0.01f;
		var under = Clear( Scene.Trace.Sphere( (0.3f - skin) * Metre, C - Vector3.Up * 0.3f * Metre, C - Vector3.Up * 1.5f * Metre ) ).Run();
		if ( under.Hit || under.StartedSolid ) return false;
		var body = new Capsule( Vector3.Up * -0.6f * Metre, Vector3.Up * 0.6f * Metre, (0.3f - skin) * Metre );
		var bodyFrom = C - Vector3.Up * 0.9f * Metre;
		var touch = Clear( Scene.Trace.Capsule( body, bodyFrom, bodyFrom - nf * 0.46f * Metre ) ).Run();
		if ( touch.Hit && !touch.StartedSolid && Vector3.Dot( nf, touch.HitPosition - P ) / Metre > 0.16f ) return false;
		var face = Rotation.LookAt( -nf, Vector3.Up ); var boxFrom = C - nf * 0.04f * Metre - Vector3.Up * 0.95f * Metre;
		var box = new BBox( new Vector3( -0.04f, -0.16f, -0.15f ) * Metre, new Vector3( 0.04f, 0.16f, 0.15f ) * Metre );
		var wall = Clear( Scene.Trace.Box( box, boxFrom, boxFrom - nf * 0.48f * Metre ).Rotated( face ) ).Run();
		free = !(wall.Hit || wall.StartedSolid);
		return true;
	}

	/// <summary>0x142f11f60: her body (a capsule of radius r, 0.9 m either side of its middle) from `from` along `dir`: hit, place (its distance less r), distance.</summary>
	(bool Hit, Vector3 At, float Distance) BodySweep( Vector3 from, Vector3 dir, float length, float r )
	{
		var cap = new Capsule( Vector3.Up * -(0.9f - r) * Metre, Vector3.Up * (0.9f - r) * Metre, r * Metre );
		var tr = Scene.Trace.Capsule( cap, from, from + dir * length * Metre ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		if ( !tr.Hit || tr.StartedSolid ) return (false, from + dir * length * Metre, length);
		float d = MathF.Max( 0, tr.Distance / Metre - r ); return (true, from + dir * d * Metre, d);
	}

	/// <summary>The sideways search (0x142ef9f00) from the Connect joint's ledge, the way she goes.</summary>
	ClimbFind ClimbSide( Vector3 connect, Vector3 normal, Vector3 here, bool left )
	{
		var n = normal.WithZ( 0 ); if ( n.Length < 1e-3f ) return default; n = n.Normal;
		var into = Rotation.FromYaw( YawOf( -n ) ); var o = connect + n * 0.3f * Metre; var dir = left ? into.Left : into.Right;
		ClimbFind Keep( ClimbFind f, int corner )
		{
			if ( f.Type == ObstacleLedge ) f.Type = corner;
			return MathF.Abs( f.V ) <= 0.16f && ClimbKind( f.Type ) && f.CanHang ? f : default;
		}
		var a = BodySweep( o - Vector3.Up * 0.9f * Metre, dir, 1.62f, 0.15f );
		if ( a.Hit && a.Distance <= 0.35f )
		{
			var ins = ClimbSearchFrom( a.At + Vector3.Up * 0.9f * Metre, Rotation.LookAt( dir, Vector3.Up ), -0.19f, 0.38f, false, here, o );
			sideNote = $"inside a {a.Distance:0.00}: type {ins.Type} v {ins.V:0.00} h {ins.H:0.00} hang {ins.CanHang} cols {lastColumns}";
			return Keep( ins, 9 );
		}
		var o2 = o + dir * 0.58f * Metre;
		var past = ClimbSearchFrom( o2, into, -0.13f, 0.35f, false, here, o );
		sideNote = $"a {(a.Hit ? a.Distance.ToString( "0.00" ) : "-")}; past type {past.Type} v {past.V:0.00} h {past.H:0.00} hang {past.CanHang} cols {lastColumns}";
		if ( ClimbDistance( past ) <= 1.03f && MathF.Abs( past.H ) >= 0.13f && ClimbKind( past.Type ) && past.CanHang ) return past;
		var b = BodySweep( o2 - Vector3.Up * 0.9f * Metre, into.Forward, 0.62f, 0.15f );
		if ( !b.Hit )
			return Keep( ClimbSearchFrom( b.At + Vector3.Up * 0.9f * Metre + dir * 0.04f * Metre, Rotation.LookAt( -dir, Vector3.Up ), -0.19f, 0.38f, false, here, o ), 8 );
		// nothing: the free-climb query 0.3 m along the way from the origin, radius 0.32 (0x142f12190), measured from the origin
		if ( SplineLedge( o + dir * 0.3f * Metre, 0.32f, o, here ) is { } sl )
		{
			var f = new ClimbFind { Type = ObstacleLedge, Position = sl.Position, Normal = sl.Normal, TopNormal = Vector3.Up };
			f.CanHang = FindHang( sl.Position, sl.Normal, out f.HangFree );
			if ( f.CanHang ) { var pp = o - sl.Normal * Vector3.Dot( o - sl.Position, sl.Normal ); var dd = (sl.Position - pp) / Metre; f.V = Vector3.Dot( dd, Vector3.Up ); f.H = Vector3.Dot( dd, Vector3.Cross( sl.Normal, Vector3.Up ).Normal ); return f; }
		}
		return default;
	}

	/// <summary>A corner or the way past a gap: its blend, master and the ledge to align to (IntoLedgeAlign from the active ledge).</summary>
	bool BeginCorner( bool left, bool fastShimmy )
	{
		string side = left ? "Left" : "Right"; FaithSequence master = null;
		cornerLine = null; climbSpace = null;
		if ( climb.Type == 9 )
		{
			if ( FaithPoses.Space( "HangCornerInside" + side ) is not { } sp || FaithPoses.Sequence( sp.Master ) is not { } m ) return false;
			climbSpace = sp; master = m; climbX = left ? -1 : 1; climbY = hangFreeFloat; hang = Hangs.CornerIn;
		}
		else if ( climb.Type == 8 )
		{
			// HangCornerOutside*Slow from the normal climb and the idle, *Fast from the fast climb; HangFreeFloat picks the free line
			cornerFast = fastShimmy;
			string name = hangFreeFloat >= 0.5f ? $"HangClimbFreeOutside{side}_Blendspace" : fastShimmy ? $"HangClimbOutsideFast{side}_Blendspace" : $"HangClimbOutside{side}_Blendspace";
			if ( FaithPoses.Line( name ) is not { } line || FaithPoses.Sequence( line.Master ) is not { } m ) return false;
			cornerLine = line; master = m; cornerYaw = HangLook(); hang = Hangs.CornerOut;
		}
		else
		{
			if ( FaithPoses.Sequence( hangFree ? (left ? "HangFreeShimmyLeftSeq" : "HangFreeShimmyRightSeq") : (left ? "HangClimbLeftSeq" : "HangClimbRightSeq") ) is not { } m ) return false;
			master = m; hang = Hangs.PastObstacle;
		}
		climbMaster = master; hangSeq = master; hangTick = 0; climbW = 0; climbMoved = false; shimmyLeft = left; cornerRate = 1; cornerYawWas = YawOf( -hangN.WithZ( 0 ).Normal );
		climbFromL = hangL; climbFromN = hangN; climbToL = climb.Position; climbToN = climb.Normal.WithZ( 0 ).Normal; climbToFree = climb.HangFree; LayerHolds( Holding.NextLedge, climb.Thing, climb.Shape );
		shimmyBlocked = false;   // "Reset ClimbSystem.IsBlocked"
		Change( 10 ); hangNote = $"{hang} {master.Name}";
		return true;
	}

	/// <summary>The clips of an outside corner's line at the locked look, at the master's phase (for the pose and Connect).</summary>
	(FaithPoses.Clip Clip, float Time, float W)[] CornerClips()
	{
		if ( cornerLine is null || climbMaster is null ) return Array.Empty<(FaithPoses.Clip, float, float)>();
		var w = cornerLine.Weights( cornerYaw ); float phase = Math.Clamp( Shown( hangTick ) / MathF.Max( 1, climbMaster.Ticks ), 0, 1 );
		return Enumerable.Range( 0, w.Length ).Where( i => w[i] > 0 && FaithPoses.Get( cornerLine.Sequence[i] ) is not null )
			.Select( i => { var c = FaithPoses.Get( cornerLine.Sequence[i] ); return (c, phase * (c.Frames.Length - 1) / c.Rate, w[i]); } ).ToArray();
	}

	/// <summary>A corner / past-the-gap tick: Connect from the active ledge to the found one by the master's align weight; then on or the idle.</summary>
	Vector3 CornerStep( Vector3 here, float dt, out float yaw, bool stickLeft, bool stickRight )
	{
		if ( hang == Hangs.CornerIn && climbSpace is not null && hangTick > 0 )
		{
			// X = Input.MagnitudeLeftRight, live (the node's SyncPointBlendSpace; user 2026-12-21, in the game: the key held turns her the fast
			// way, let go the slow way): her side's half only (left -1..0, right 0..1); keyboard: 1 held, 0 let go (-> the 0.3 normal item)
			float x = -held.Move.y; climbX = shimmyLeft ? Math.Clamp( x, -1, 0 ) : Math.Clamp( x, 0, 1 );
			// the move's clock runs at the blend's length (its items' ticks by weight: the fast 28, the normal 82; INFERRED - the sync points read as
			// the locomotion's, each item stretched to the blended length); hangTick stays the master's tick for its tags and its end
			var bw = climbSpace.Weights( climbX, climbY ); float len = 0, wsum = 0;
			for ( int i = 0; i < bw.Length; i++ ) if ( bw[i] > 0 && climbSpace.Sequence[i] is { } n && FaithPoses.Sequence( n ) is { } s ) { len += bw[i] * s.Ticks; wsum += bw[i]; }
			cornerRate = wsum > 0 && len > 0 ? climbMaster.Ticks / (len / wsum) : 1; hangTick += dt * 60 * (cornerRate - 1);
		}
		float w = climbMaster.FloatAt( "ClimbSystem.Ledge.AlignmentWeight", Shown( hangTick, hang == Hangs.CornerIn ? cornerRate : 1 ) ) ?? (climbW > 0 ? 1 : 0); climbW = MathF.Max( climbW, Math.Clamp( w, 0, 1 ) );
		var L = Vector3.Lerp( climbFromL, climbToL, climbW ); float fromYaw = YawOf( -climbFromN ), toYaw = YawOf( -climbToN ); yaw = fromYaw + Wrap( toYaw - fromYaw ) * climbW;
		// the corners' PamplonaSteeringTag is mode 3 (inside 0..82, outside from 4): her look follows her trajectory's turn (feature +0xdfc,
		// 0x142f2c410; LookFollows) - the camera goes round the corner with her (user 2026-12-21: the turn and the idle after it flicked; with
		// the look left behind the idle reached the other way)
		if ( climbMaster.Steering.Any( w => hangTick >= w.From && hangTick <= w.To && w.What is "0" or "2" or "3" or "4" ) ) LookFollows( cornerYawWas, yaw );
		cornerYawWas = yaw;
		if ( climbW >= 1 && !climbMoved ) { hangL = climbToL; hangN = climbToN; hangFree = climbToFree; climbMoved = true; LayerReached(); }
		// Connect of what plays
		var connect = Vector3.Zero; float sum = 0; float shown = Shown( hangTick );
		if ( hang == Hangs.CornerIn ) foreach ( var (s, t, iw) in ClimbItems() ) { connect += ConnectModel( s, t ) * iw; sum += iw; }
		else if ( hang == Hangs.CornerOut ) foreach ( var (c, time, iw) in CornerClips() ) { connect += ConnectOfClip( c, time ) * iw; sum += iw; }
		else { connect = ConnectModel( climbMaster, Math.Min( shown, climbMaster.Ticks ) ); sum = 1; }
		if ( sum > 0 ) connect /= sum;
		yaw = BlendedYaw( yaw ); var placed = L - Rotation.FromYaw( yaw ) * Blended( connect );
		bool atEnd = hangTick >= climbMaster.Ticks || climbMaster.Open( "EndBranch", hangTick );
		if ( atEnd )
		{
			if ( !climbMoved ) { hangL = climbToL; hangN = climbToN; hangFree = climbToFree; climbMoved = true; LayerReached(); }
			bool held1 = shimmyLeft ? stickLeft : stickRight;
			if ( held1 && BeginShimmy( shimmyLeft ) ) return placed;
			ClimbToIdle( placed );
		}
		return placed;
	}

	/// <summary>The Connect joint of a clip at a time, in her model.</summary>
	Vector3 ConnectOfClip( FaithPoses.Clip clip, float time )
	{
		int connect = Array.IndexOf( FaithPoses.Bones ?? Array.Empty<string>(), "Connect" ); if ( connect < 0 ) return Vector3.Zero;
		var parents = FaithPoses.Parents; var chain = new System.Collections.Generic.List<int>(); for ( int b = connect; b >= 0 && chain.Count < 64; b = parents[b] ) chain.Add( b );
		var m = global::Transform.Zero; bool first = true;
		for ( int i = chain.Count - 1; i >= 0; i-- ) { var l = SampleBone( clip, time, chain[i] ); m = first ? l : m.ToWorld( l ); first = false; }
		return m.Position;
	}
}
