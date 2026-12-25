using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith's pose, stage B (2026-12-19). Her clips are sampled and blended here and written to her bones, so that her locomotion is the
// game's blend spaces rather than one clip at a time: the camera rides her CameraJoint, and a snap from one clip to the next jolted it.
// From the data (C:\FrostbitePort\reference\faith_map, FAITH_MAP 2c): Faith.Locomotion's Fwd/FwdLeft/FwdRight/Bwd nodes each play a
// SyncPointBlendSpaceController over Character.MovingAngle (x, radians, left negative) and Character.MovingSpeedXZ (y, m/s); its BlendSpace
// is a Voronoi diagram of items (a position and a SyncPointController wrapping one clip) cut into triangles; the signals may change by at
// most SignalXMaxInc/Dec and SignalYMaxInc/Dec a tick; each wrapped clip has sync-point times and a number of cycles; a ClipController's
// NumTicks are 60 Hz ticks. Blends between nodes take their IBlendAsset's BlendTime (ticks).
// Stand-ins, said plainly (GAPS.md): which node is active comes from the stick's sector (Input.FaithLocoDir is the kernel's
// AngleDiscretisizer, whose code is not traced); a point outside every triangle takes the triangle it is least outside of, weights clamped
// (the data's Edges are for that, not decoded); the cycle bookkeeping is the plain reading of sync points (each item's cycle stretched to
// the blended cycle length); the starts, stops and turn-in-place choosers are not played yet.

/// <summary>One of her locomotion blend spaces, as the city's animation package has it.</summary>
sealed class FaithBlendSpace
{
	/// <summary>The master's clip (a SyncPointController around a clip) and its cycles: its tags set StandMirroredBool.</summary>
	public string MasterClip; public int MasterCycles = 1;
	public string Name;
	public float XMin, XMax, YMin, YMax, XInc, XDec, YInc, YDec;
	public int CyclesToPlay;
	public Vector2[] At; public string[] Clip; public int[] Cycles;
	/// <summary>Items that wrap sequences (the hang climbs' HangClimb32/64Up*Seq): the sequence names (null for clip items); and the master sequence (MasterControllerAsset's subject).</summary>
	public string[] Sequence; public string Master;
	public int[][] Triangles;

	public static FaithBlendSpace Read( AntPackage p, string controller )
	{
		var c = p.Find( "SyncPointBlendSpaceControllerAsset", controller ); if ( !c.Valid ) return null;
		var bs = p.Find( c.Guid( "SubjectControllerAsset" ) ); if ( !bs.Valid ) return null;
		var vd = bs.Struct( "VoronoiDiagram" ); var items = vd.Items( "Items" );
		var s = new FaithBlendSpace
		{
			Name = controller,
			XMin = c.Float( "RegionXMin" ), XMax = c.Float( "RegionXMax" ), YMin = c.Float( "RegionYMin" ), YMax = c.Float( "RegionYMax" ),
			XInc = c.Float( "SignalXMaxInc" ), XDec = c.Float( "SignalXMaxDec" ), YInc = c.Float( "SignalYMaxInc" ), YDec = c.Float( "SignalYMaxDec" ),
			CyclesToPlay = Math.Max( 1, c.Int( "NumCyclesToPlay" ) ),
			At = new Vector2[items.Length], Clip = new string[items.Length], Cycles = new int[items.Length], Sequence = new string[items.Length],
		};
		if ( p.Find( c.Guid( "MasterControllerAsset" ) ) is { Valid: true } mw && p.Find( mw.Guid( "SubjectControllerAsset" ) ) is { Valid: true } ms && ms.TypeName == "SequenceContainerAsset" ) { s.Master = ms.String( "__name" ); s.MasterCycles = Math.Max( 1, mw.Int( "NumCycles" ) ); }
		if ( p.Find( c.Guid( "MasterControllerAsset" ) ) is { Valid: true } mw2 && p.Find( mw2.Guid( "SubjectControllerAsset" ) ) is { Valid: true } mc2 && mc2.TypeName == "ClipControllerAsset" ) { s.MasterClip = mc2.String( "__name" ); s.MasterCycles = Math.Max( 1, mw2.Int( "NumCycles" ) ); }
		for ( int i = 0; i < items.Length; i++ )
		{
			var pos = items[i].Struct( "Position" ); s.At[i] = new Vector2( pos.Float( "x" ), pos.Float( "y" ) );
			var wrap = p.Find( items[i].Guid( "BlendAsset" ) ); s.Cycles[i] = Math.Max( 1, wrap.Valid ? wrap.Int( "NumCycles" ) : 1 );
			var clip = wrap.Valid ? p.Find( wrap.Guid( "SubjectControllerAsset" ) ) : default;
			bool itemMirror = wrap.Valid && wrap.Int( "Mirrored" ) != 0; // SyncPointControllerAsset Mirrored
			if ( clip.Valid && clip.TypeName == "SequenceContainerAsset" ) { s.Sequence[i] = clip.String( "__name" ); var cut0 = AntSequences.CutsOf( p, s.Sequence[i] ).FirstOrDefault(); s.Clip[i] = cut0 is null ? null : cut0.Clip + (cut0.Mirror != itemMirror ? FaithMirror.Suffix : ""); continue; } // BlendSpaceCrouchLoco wraps sequences
			var anims = clip.Valid ? clip.Guids( "Anims" ) : Array.Empty<Guid>();
			s.Clip[i] = anims.Length > 0 && p.Find( anims[0] ) is { Valid: true } raw ? raw.String( "__name" ) + (itemMirror ? FaithMirror.Suffix : "") : null;
		}
		s.Triangles = vd.Items( "Triangles" ).Select( t => t.Ints( "V" ) ).Where( v => v.Length == 3 ).ToArray();
		return s;
	}

	/// <summary>
	/// A SignalBlendSpaceController whose items are clips (ClipController, or a PhaseController around one): the hang idles' look up / down
	/// (HangIdle*BlendSpace over Character.AimPitch.SpringFloat) and the free hang's poses (HangFreePose*_BlendSpace over the hang yaw and it).
	/// </summary>
	public static FaithBlendSpace ReadSignal( AntPackage p, string controller )
	{
		var c = p.Find( "SignalBlendSpaceControllerAsset", controller ); if ( !c.Valid ) return null;
		var bs = p.Find( c.Guid( "SubjectControllerAsset" ) ); if ( !bs.Valid ) return null;
		var vd = bs.Struct( "VoronoiDiagram" ); var items = vd.Items( "Items" );
		var s = new FaithBlendSpace
		{
			Name = controller, XMin = c.Float( "RegionXMin" ), XMax = c.Float( "RegionXMax" ), YMin = c.Float( "RegionYMin" ), YMax = c.Float( "RegionYMax" ),
			XInc = c.Float( "SignalXMaxInc" ), XDec = c.Float( "SignalXMaxDec" ), YInc = c.Float( "SignalYMaxInc" ), YDec = c.Float( "SignalYMaxDec" ),
			At = new Vector2[items.Length], Clip = new string[items.Length], Cycles = new int[items.Length], Sequence = new string[items.Length],
		};
		if ( p.Find( c.Guid( "MasterControllerAsset" ) ) is { Valid: true } m && m.TypeName == "SequenceContainerAsset" ) s.Master = m.String( "__name" );
		for ( int i = 0; i < items.Length; i++ )
		{
			var pos = items[i].Struct( "Position" ); s.At[i] = new Vector2( pos.Float( "x" ), pos.Float( "y" ) ); s.Cycles[i] = 1;
			var a = p.Find( items[i].Guid( "BlendAsset" ) ); if ( a.Valid && a.TypeName == "PhaseControllerAsset" ) a = p.Find( a.Guid( "SubjectControllerAsset" ) );
			var anims = a.Valid && a.TypeName == "ClipControllerAsset" ? a.Guids( "Anims" ) : Array.Empty<Guid>();
			s.Clip[i] = anims.Length > 0 && p.Find( anims[0] ) is { Valid: true } raw ? raw.String( "__name" ) : null;
		}
		s.Triangles = vd.Items( "Triangles" ).Select( t => t.Ints( "V" ) ).Where( v => v.Length == 3 ).ToArray();
		return s;
	}

	/// <summary>Each item's weight at (x, y): barycentric in the triangle holding the point (or least outside of it).</summary>
	public float[] Weights( float x, float y )
	{
		var w = new float[At.Length]; if ( Triangles.Length == 0 ) return w;
		float best = float.NegativeInfinity; float b0 = 0, b1 = 0, b2 = 0; int[] tri = null;
		foreach ( var t in Triangles )
		{
			Vector2 a = At[t[0]], b = At[t[1]], c = At[t[2]];
			float d = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y); if ( MathF.Abs( d ) < 1e-8f ) continue;
			float l0 = ((b.y - c.y) * (x - c.x) + (c.x - b.x) * (y - c.y)) / d, l1 = ((c.y - a.y) * (x - c.x) + (a.x - c.x) * (y - c.y)) / d, l2 = 1 - l0 - l1;
			float worst = MathF.Min( l0, MathF.Min( l1, l2 ) ); if ( worst > best ) { best = worst; b0 = l0; b1 = l1; b2 = l2; tri = t; }
		}
		if ( tri is null )
		{
			// every triangle flat: the items lie on a line (LadderSlidePose*_BlendSpace: all at y 0) - between the two neighbours along the axis
			// that varies (as the hang idle's line of items)
			if ( At.Length == 0 ) return w; bool alongX = At.Max( a => a.x ) - At.Min( a => a.x ) >= At.Max( a => a.y ) - At.Min( a => a.y );
			float v = alongX ? Math.Clamp( x, At.Min( a => a.x ), At.Max( a => a.x ) ) : Math.Clamp( y, At.Min( a => a.y ), At.Max( a => a.y ) ); int lo = -1, hi = -1;
			float P( int i ) => alongX ? At[i].x : At[i].y;
			for ( int i = 0; i < At.Length; i++ ) { if ( P( i ) <= v && (lo < 0 || P( i ) > P( lo )) ) lo = i; if ( P( i ) >= v && (hi < 0 || P( i ) < P( hi )) ) hi = i; }
			if ( lo < 0 ) lo = hi; if ( hi < 0 ) hi = lo; float span = P( hi ) - P( lo ), u = span > 1e-5f ? (v - P( lo )) / span : 0; w[lo] += 1 - u; w[hi] += u;
			return w;
		}
		if ( best < -1e-4f )
		{
			// outside every triangle: the nearest point on the triangles' edges, between that edge's two items (the diagram keeps its hull edges;
			// INFERRED: the runtime's clamp is not read). The least-outside triangle picked through ties: a climb space at stick 0, below its items
			// at 0.5 / 0.95, took LadderClimbUpRight135 (Connect turned 135 deg) for the straight-on clip and turned her round on the ladder.
			float bestD = float.PositiveInfinity; int ea = -1, eb = -1; float eu = 0; var p = new Vector2( x, y );
			foreach ( var t in Triangles )
			{
				Vector2 a = At[t[0]], b = At[t[1]], c = At[t[2]];
				if ( MathF.Abs( (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y) ) < 1e-8f ) continue;
				for ( int k = 0; k < 3; k++ )
				{
					int i0 = t[k], i1 = t[(k + 1) % 3]; var e = At[i1] - At[i0]; float len2 = e.x * e.x + e.y * e.y;
					float u = len2 > 1e-12f ? Math.Clamp( ((p.x - At[i0].x) * e.x + (p.y - At[i0].y) * e.y) / len2, 0, 1 ) : 0;
					var q = At[i0] + e * u; float dd = (p - q).LengthSquared; if ( dd < bestD ) { bestD = dd; ea = i0; eb = i1; eu = u; }
				}
			}
			if ( ea >= 0 ) { w[ea] += 1 - eu; w[eb] += eu; return w; }
		}
		b0 = MathF.Max( 0, b0 ); b1 = MathF.Max( 0, b1 ); b2 = MathF.Max( 0, b2 ); float sum = b0 + b1 + b2; if ( sum <= 0 ) { b0 = 1; sum = 1; }
		w[tri[0]] += b0 / sum; w[tri[1]] += b1 / sum; w[tri[2]] += b2 / sum;
		return w;
	}
}

/// <summary>
/// One of her sequences (SequenceContainerAsset): the pieces of clips it plays and, from its tags, when which driver moves her
/// (DriverTag: a WalkingDriver, a CollisionDriver that lets the clip's own motion move her, ...), the steering mode (PamplonaSteeringTag)
/// and the windows a transition may leave by (BranchOutPointTag / EvalBranchOutPointTag and their BranchType: MoveOut, JumpBranch,
/// FallOut, EndBranch). Times in 60 Hz ticks from the sequence's start. A driver tag that is a point (EndLinkOffset 0) with LinkFlags bit
/// 128 is read as lasting to the end (the only DriverTags seen are such: 0..0, flags 160).
/// </summary>
sealed class FaithSequence
{
	public sealed record Window( float From, float To, string What );
	public string Name; public float Ticks;
	/// <summary>The EndBranch window's own blend (its BlendAsset's BlendTime, ticks; -1 none): where the transition out has no OverrideBlend.</summary>
	public float EndBlend = -1;
	/// <summary>Each branch window's own blend (its BlendAsset): the blend of a transition out by that window that has no OverrideBlend.</summary>
	public readonly Dictionary<string, FaithBlend> WindowBlends = new();
	public List<ClipCut> Cuts = new();
	public readonly List<Window> Drivers = new(), Steering = new(), Branches = new(), BranchIns = new();
	/// <summary>A point window (EndLinkOffset 0) is open on the step that reaches it: crossed between `from` (exclusive) and `to`.</summary>
	public bool Crossed( string branch, float from, float to ) => Branches.Any( w => w.What == branch && w.From > from && w.From <= to );
	/// <summary>
	/// BoolGameStateTags setting a state true while their window runs (ResetOnLeave): What = the state's name (Character.EnableHandIKLeft /
	/// Right, Character.ForceLeft / RightFootIK ...). The hang idles carry them on their camera actors.
	/// </summary>
	public readonly List<Window> States = new();
	/// <summary>Every BoolGameStateTag: its state, window and value (0 as well as 1).</summary>
	public readonly List<(string State, float From, float To, bool Value)> BoolSets = new();
	public bool StateOn( string state, float tick ) => States.Any( w => w.What == state && tick >= w.From && tick <= w.To );
	/// <summary>A PamplonaSteeringTag that sets a camera constraint (its CameraConstraintTag base): look pitch limits, softness, speed (degrees; 0 speed = the default).</summary>
	/// <summary>Enable: the tag's TagEnable state (MonitoredTag), null for always (WallrunLow's constraints per side).</summary>
	public sealed record Limit( float From, float To, float MinPitch, float MaxPitch, float PitchSoftness, float Speed, float MinYaw = -360, float MaxYaw = 360, float YawSoftness = 0, string Enable = null );
	public readonly List<Limit> Limits = new();
	/// <summary>The last constraint on at the tick; a tag with a TagEnable only where <paramref name="on"/> says its state is true (all of them without it).</summary>
	public Limit LimitAt( float tick, Func<string, bool> on = null ) => Limits.LastOrDefault( w => tick >= w.From && tick <= w.To && (w.Enable is null || on is null || on( w.Enable )) );
	/// <summary>
	/// Her trajectory through the sequence, per tick (s&amp;box metres in the sequence's own space; Facing = the trajectory's yaw + 90, as a pair's
	/// SlavePath): for sequences whose clip motion moves her in the air (the wall-climb's 180 turn and shifts); null where not read.
	/// </summary>
	public (float X, float Y, float Z, float Facing)[] Path;
	/// <summary>
	/// Character.Weight.CameraAim over the sequence (FloatGameStateTag, Mode 1: Value times its SplineRaw, one byte a tick, 255 = 1): the weight
	/// of the CameraJoint rig op that lays the look on the animated camera. Outside its window the state is back at its default, 1.
	/// </summary>
	public (float From, float Value, byte[] Spline)? CameraAim;
	/// <summary>
	/// Every FloatGameStateTag (Mode 1: Value times its SplineRaw, one byte a tick, 255 = 1; no spline: Value): the state's name, window, value,
	/// spline. ClimbSystem.Ledge.AlignmentWeight in the hang climbs (HangClimb64UpLeftSeq: 0 -> 1 over ticks 0..17, then 1 to 27).
	/// </summary>
	public readonly List<(string State, float From, float To, float Value, byte[] Spline)> Floats = new();
	/// <summary>Its TrajectoryRotationTag's TimeTilAlign (seconds): her trajectory's up goes to Floor.Normal over it (all five in the data do, kept up to date each tick).</summary>
	public float? Tilt;
	/// <summary>A FloatGameStateTag's ResetOnLeave (its GameStateTagAsset base) by state: what its window's end does to the state (0x142b5fb30):
	/// 1 = the state's default, 2 = the value from before the window began (saved at its start, 0x142b5f850), 0 = the window's own last value.</summary>
	public readonly Dictionary<string, int> FloatLeaves = new();
	/// <summary>
	/// Its marks for sounds: MovementImpactTagAsset (Impact: ImpactId, a hand or foot coming down - FootPlantLandHard, HandLandRight ...) and
	/// FbTagAsset (FbTagId - BodyRollStartSoft, VaultCloth, Jump ...): from the tick it begins to the tick it ends (a point: both the same).
	/// </summary>
	public readonly List<(float From, float To, int Id, bool Impact)> Marks = new();
	/// <summary>IntegerGameStateTags: the state, the tick it is set at, the value (HangClimb64UpStartSeq sets ClimbUpHandInteger to 1 at 0).</summary>
	public readonly List<(string State, float At, int Value)> IntSets = new();
	/// <summary>
	/// A FloatGameStateTag's 8-float Spline (SplineStorageFlags 35) as a byte a tick over its window (span ticks, 255 = 1). INFERRED, the
	/// game's evaluation not read: a cubic Bezier, the first four floats its x control points, the last four its y (every one of the 46 runs
	/// (0, 0) to (1, 1): 0 0.5 0.5 1 | 0 0.5 0.5 1 straight, 0 0.301 0.765 1 | 0 -0.001 1.001 1 eased; as keys, 0 1 0.9 1 would go back in
	/// time), y read where x = the window's phase. The fast inside corner holds the same weight as bytes: a straight 0..255.
	/// </summary>
	public static byte[] BakeCurve( float[] c, int span )
	{
		span = Math.Max( 1, span ); var bytes = new byte[span + 1];
		static float B( float p0, float p1, float p2, float p3, float s ) { float r = 1 - s; return r * r * r * p0 + 3 * r * r * s * p1 + 3 * r * s * s * p2 + s * s * s * p3; }
		for ( int i = 0; i <= span; i++ )
		{
			float u = (float)i / span, lo = 0, hi = 1;
			for ( int k = 0; k < 30; k++ ) { float m = (lo + hi) * 0.5f; if ( B( c[0], c[1], c[2], c[3], m ) < u ) lo = m; else hi = m; }
			bytes[i] = (byte)Math.Clamp( MathF.Round( B( c[4], c[5], c[6], c[7], (lo + hi) * 0.5f ) * 255 ), 0, 255 );
		}
		return bytes;
	}
	/// <summary>The state's value at a tick from the last window holding it, or null outside every window.</summary>
	public float? FloatAt( string state, float tick )
	{
		for ( int k = Floats.Count - 1; k >= 0; k-- )
		{
			var f = Floats[k]; if ( f.State != state || tick < f.From || tick > f.To ) continue;
			if ( f.Spline is not { Length: > 0 } sp ) return f.Value;
			float i = Math.Clamp( tick - f.From, 0, sp.Length - 1 ); int a = (int)i, b = Math.Min( a + 1, sp.Length - 1 ); float u = i - a;
			return f.Value * (sp[a] + (sp[b] - sp[a]) * u) / 255f;
		}
		return null;
	}
	/// <summary>
	/// The sequence's DashDriverAsset (DriverTag, all named "Dash Driver"): Direction (1 forward, 2 left, 3 right, 4 back: the runtime ctor
	/// 0x142ee0aa0 takes the trajectory's forward, its -side, +side or -forward), DashStartSpeed -> DashEndSpeed (m/s, by the driver's progress),
	/// AngleSpeed / MaximumAngleOffset (deg/s, deg), StopAtLedgeEnabled (Constant.True on the dashes; the speed run's master clip has none),
	/// and the tag's window (ticks) whose share run is the progress (driver state +0x84 / +0x80, 0x142cdcc50).
	/// </summary>
	public (int Direction, float Start, float End, float AngleSpeed, float MaxOffset, bool StopAtLedge, float From, float To)? Dash;
	/// <summary>A Pamplona LookAt Tag (LookAtTag: Mode, Angle deg, UseShortestPath, TicksToReachTarget, LerpType; the quick turn's Turn180 Node: 1, 180, 1, 20, 0).</summary>
	public (int Mode, float Angle, bool ShortestPath, int Ticks, int Lerp)? LookAt;
	/// <summary>A DashCompensationDriverAsset (the DashBackExit node's tag): CompensationTime, CompensationSpeed, CompensationExitSpeed, AngleSpeed, MaximumAngleOffset.</summary>
	public (float Time, float Speed, float ExitSpeed, float AngleSpeed, float MaxOffset)? DashBack;
	/// <summary>The sequence's VaultDriverAsset (ticks): StartFullAlignTick, EndFullAlignTick, ExtraHeightAlignTicks, PostStopBranchTick.</summary>
	public (float Start, float End, float Extra, float PostStop)? Vault;
	/// <summary>The VaultDriverAsset's EndPosition state (MovementSystem.Obstacle.EndPositionMax for vaults over, ...Min for vaults onto).</summary>
	public string VaultEnd;
	/// <summary>The VaultControllerAsset of the table row: Pre/PostAlignMinimum/MaximumRatio, Minimum/MaximumEndSpeed.</summary>
	public (float PreMin, float PreMax, float PostMin, float PostMax, float EndMin, float EndMax)? VaultRates;
	public float? CameraAimAt( float tick )
	{
		if ( CameraAim is not { } a || tick < a.From || a.Spline.Length == 0 ) return null; float i = tick - a.From; if ( i > a.Spline.Length - 1 ) return null;
		int k = Math.Min( (int)i, a.Spline.Length - 1 ), k2 = Math.Min( k + 1, a.Spline.Length - 1 ); float u = i - k;
		return a.Value * (a.Spline[k] * (1 - u) + a.Spline[k2] * u) / 255f;
	}

	public static FaithSequence Read( AntPackage p, string name, bool mirror = false )
	{
		var sq = p.Find( "SequenceContainerAsset", name ); if ( !sq.Valid ) return null;
		var actor = sq.Guids( "ActorAssets" ).Select( p.Find ).FirstOrDefault( a => a.Valid && a.TypeName == "ActorControllerAsset" );
		var cuts = AntSequences.CutsOf( p, name );
		// a mirrored piece (or a MirrorController around the sequence, which turns every piece's mirroring over) plays its clip's mirrored copy
		foreach ( var cut in cuts ) if ( cut.Mirror != mirror ) cut.Clip += FaithMirror.Suffix;
		if ( !actor.Valid )
		{
			// a sequence whose only actor is a camera (the hang idles: HangIdleRightSeq): its body clip still plays; its length from the clip pieces
			if ( cuts.Count == 0 )
			{
				// none at all: a signal blend space's master (LadderStartTopRightSeq: the body is the blend space's clips) - its camera's tags and length
				var c0 = sq.Guids( "ActorAssets" ).Select( p.Find ).FirstOrDefault( a => a.Valid && a.TypeName == "CameraControllerAsset" );
				if ( !c0.Valid || c0.Float( "Length" ) <= 0 ) return null;
				var tagsOnly = new FaithSequence { Name = name, Ticks = c0.Float( "Length" ) }; Tags( p, c0, tagsOnly ); return tagsOnly;
			}
			var only = new FaithSequence { Name = name, Ticks = cuts.Max( c => c.At + (c.To - c.From) / MathF.Max( c.Scale, 1e-3f ) ) * 2, Cuts = cuts };
			// its camera actor's tags (the hang idles' Character.EnableHandIK* windows)
			var cam = sq.Guids( "ActorAssets" ).Select( p.Find ).FirstOrDefault( a => a.Valid && a.TypeName == "CameraControllerAsset" );
			if ( cam.Valid ) Tags( p, cam, only );
			return only;
		}
		var q = new FaithSequence { Name = name, Ticks = actor.Float( "Length" ), Cuts = cuts };
		Tags( p, actor, q ); return q;
	}

	/// <summary>One actor's part of a pair (a CharacterInteraction's slave: Faith's half), as a sequence: its pieces and its own tags.</summary>
	public static FaithSequence ReadActor( AntPackage p, AntPackage.Item actor, string name )
	{
		if ( !actor.Valid ) return null; var cuts = AntSequences.ActorCuts( p, actor, name ); if ( cuts.Count == 0 ) return null;
		foreach ( var cut in cuts ) if ( cut.Mirror ) cut.Clip += FaithMirror.Suffix;
		var q = new FaithSequence { Name = name, Ticks = actor.Float( "Length" ), Cuts = cuts }; Tags( p, actor, q ); return q;
	}

	/// <summary>A MirrorController (ControllerAsset, PhaseOffset): its sequence with every piece's mirroring turned over, under the controller's name.</summary>
	public static FaithSequence ReadMirrored( AntPackage p, string name )
	{
		var mc = p.Find( "MirrorController", name ); if ( !mc.Valid ) return null;
		var target = p.Find( mc.Guid( "ControllerAsset" ) ); if ( !target.Valid || target.TypeName != "SequenceContainerAsset" ) return null;
		var q = Read( p, target.String( "__name" ), true ); if ( q is not null ) q.Name = name; return q;
	}

	/// <summary>Any controller's own tags as a sequence of the given length (the Shift speed run's master clip, Shift_Loco_Jog_Fwd: its windows and driver).</summary>
	public static FaithSequence ReadController( AntPackage p, string type, string name, float ticks )
	{
		var n = p.Find( type, name ); if ( !n.Valid ) return null;
		var q = new FaithSequence { Name = name, Ticks = ticks }; Tags( p, n, q ); return q;
	}

	/// <summary>A table row that is a clip by itself (a ClipControllerAsset: UncontrolledSlideStart): NumTicks long, TimeScale clip frames a tick.</summary>
	public static FaithSequence ReadClip( AntPackage p, string name )
	{
		var c = p.Find( "ClipControllerAsset", name ); if ( !c.Valid || c.Float( "NumTicks" ) <= 0 ) return null; float scale = c.Float( "TimeScale" ); if ( scale <= 0 ) scale = 0.5f;
		var q = new FaithSequence { Name = name, Ticks = c.Float( "NumTicks" ), Cuts = new() { new ClipCut { Sequence = name, Clip = name, From = 0, To = c.Float( "NumTicks" ) * scale, Scale = scale * 2 } } };
		Tags( p, c, q ); return q;
	}

	/// <summary>A state-flow node's own tags (the Slide nodes' camera constraints): as a sequence that never ends.</summary>
	public static FaithSequence ReadNode( AntPackage p, string node )
	{
		var n = p.Find( "StateFlowNodeControllerAsset", node ); if ( !n.Valid ) return null;
		var q = new FaithSequence { Name = node, Ticks = float.MaxValue }; Tags( p, n, q ); return q;
	}

	static void Tags( AntPackage p, AntPackage.Item controller, FaithSequence q )
	{
		// the tag collection on the controller or a base of it (actors: their base; the hang idles' camera actors: further up)
		AntPackage.Item set = default;
		for ( var up = controller; up.Valid && !set.Valid; up = up.Base ) { var g = up.Guid( "TagCollectionSet" ); if ( g != default ) set = p.Find( g ); }
		if ( !set.Valid ) return;
		foreach ( var tag in set.Guids( "TagCollectionKeys" ).Select( p.Find ).Where( c => c.Valid ).SelectMany( c => c.Guids( "TagKeys" ) ).Select( p.Find ) )
		{
			if ( !tag.Valid ) continue; float at = 0, lasts = 0; int flags = 0; Guid branch = default;
			for ( var up = tag; up.Valid; up = up.Base ) { at += up.Float( "StartLinkOffset" ); lasts += up.Float( "EndLinkOffset" ); flags |= up.Int( "LinkFlags" ); if ( branch == default ) branch = up.Guid( "BranchTypeAsset" ); }
			string Named( Guid g ) => p.Find( g ) is { Valid: true } o ? o.String( "__name" ) : "";
			string Enabler() { for ( var up = tag; up.Valid; up = up.Base ) { var g = up.Guid( "TagEnable" ); if ( g != default ) return Named( g ); } return null; }
			switch ( tag.TypeName )
			{
				case "DriverTag":
					var d = p.Find( tag.Guid( "DriverAsset" ) ); if ( !d.Valid ) break;
					// "|crouch": a CollisionDriver with UseCrouchCollision (AnimationCrouchCollisionDriver: the rolls collide crouched), a walking driver's
					// base the same (CrouchWalkDriver: the late crouch landings)
					var collides = d; if ( d.TypeName == "WalkingDriverAsset" ) while ( collides.Valid && collides.TypeName != "CollisionDriverAsset" ) collides = collides.Base;
					string crouch = collides.Valid && collides.TypeName == "CollisionDriverAsset" && collides.Int( "UseCrouchCollision" ) != 0 ? "|crouch" : "";
					string railId = FaithRailDriver.Note( p, d ); // the ladder / pipe drivers: their settings, under name@id
					q.Drivers.Add( new( at, lasts <= 0 && (flags & 128) != 0 ? q.Ticks : at + lasts, (d.TypeName == "SwingJumpDriverAsset" ? "FallingDriverAsset" : d.TypeName) + ":" + d.String( "__name" ) + crouch + railId ) );
					break;
					// the spline drivers as tags themselves (the ladder and pipe sequences' "Tag Instance"s; only there): like the dash drivers, one
					// without a length runs to its sequence's end
					case "IntoSplineDriverAsset" or "FollowSplineDriverAsset":
						q.Drivers.Add( new( at, lasts > 0 ? at + lasts : q.Ticks, tag.TypeName + ":" + tag.String( "__name" ) + FaithRailDriver.Note( p, tag ) ) ); break;
				// the corner swings' SwingAroundAlignDriver, a tag itself without a length: to its sequence's end, as the dash and vault drivers
				case "WarpTrajectoryDriverAsset": q.Drivers.Add( new( at, lasts > 0 ? at + lasts : q.Ticks, tag.TypeName + ":" + tag.String( "__name" ) ) ); break;
				// a walking driver as a tag itself (the late crouch landings, two backwards exits off a line): over the whole sequence, and under a DriverTag's
				// while that is open - it is made when the sequence starts (0x142cf7220), the DriverTag's when its window opens (0x142ce2440), a tick runs
				// them in that order and a walking driver sets her move, it does not add to it (0x142f3d880): the last one counts
				case "WalkingDriverAsset": q.Drivers.Insert( 0, new( at, lasts > 0 ? at + lasts : q.Ticks, "WalkingDriverAsset:" + FaithDrivers.WalkingLike( p, tag ) ) ); break;
				// the bars' jumps: the falling drivers as tags themselves, the same
				case "FallingDriverAsset" or "SwingJumpDriverAsset": q.Drivers.Add( new( at, lasts > 0 ? at + lasts : q.Ticks, "FallingDriverAsset:" + tag.String( "__name" ) ) ); break;
				// the dash drivers are tags themselves in the dashes' sequences and the DashBackExit node (as the VaultDriverAsset)
				case "DashDriverAsset":
				{
					Guid Ref( string field ) { for ( var up = tag; up.Valid; up = up.Base ) { var g = up.Guid( field ); if ( g != default ) return g; } return default; }
					// its window, the driver's length (state +0x80): the dash and vault driver tags all have no length and no LinkFlags (read
					// 2026-12-20: VaultOverDriver, the Dash Drivers: at 0, lasts 0, flags 0), and the vault driver divides its own ticks by that
					// length, so a driver tag without one runs to its sequence's end (the setter is not located; the hanging dump's LedgeAlign
					// driver, in a looping state with no sequence end, had 0)
					float dEnd = lasts > 0 ? at + lasts : q.Ticks;
					q.Dash = (tag.Int( "Direction" ), tag.Float( "DashStartSpeed" ), tag.Float( "DashEndSpeed" ), tag.Float( "AngleSpeed" ), tag.Float( "MaximumAngleOffset" ), Named( Ref( "StopAtLedgeEnabled" ) ) == "Constant.True", at, dEnd);
					q.Drivers.Add( new( at, dEnd, "DashDriverAsset:" + tag.String( "__name" ) ) ); break;
				}
				case "TrajectoryRotationTag": q.Tilt = tag.Float( "TimeTilAlign" ); break;
				case "LookAtTag":
				{
					int ticks = tag.Int( "TicksToReachTarget" ); if ( ticks == 0 ) ticks = (int)tag.Float( "TicksToReachTarget" );
					q.LookAt = (tag.Int( "Mode" ), tag.Float( "Angle" ), tag.Int( "UseShortestPath" ) != 0, ticks, tag.Int( "LerpType" )); break;
				}
				case "DashCompensationDriverAsset":
					q.DashBack = (tag.Float( "CompensationTime" ), tag.Float( "CompensationSpeed" ), tag.Float( "CompensationExitSpeed" ), tag.Float( "AngleSpeed" ), tag.Float( "MaximumAngleOffset" ));
					q.Drivers.Add( new( at, lasts <= 0 && (flags & 128) != 0 ? q.Ticks : at + lasts, "DashCompensationDriverAsset:" + tag.String( "__name" ) ) ); break;
				case "PamplonaSteeringTag":
					float end = lasts <= 0 && (flags & 128) != 0 ? q.Ticks : at + lasts;
					q.Steering.Add( new( at, end, tag.Int( "SteeringMode" ).ToString() ) );
					if ( tag.Int( "SetCameraConstraint" ) != 0 && tag.Base is { Valid: true } cc )
						q.Limits.Add( new( at, end, cc.Float( "MinPitch" ), cc.Float( "MaxPitch" ), cc.Float( "PitchSoftness" ), cc.Float( "ConstraintSpeed" ), cc.Float( "MinYaw" ), cc.Float( "MaxYaw" ), cc.Float( "YawSoftness" ), Enabler() ) );
					break;
				// a camera constraint on its own (WallRunVerticalSeq: yaw -60..60, pitch -70..90 for ticks 0..100)
				case "CameraConstraintTag":
					q.Limits.Add( new( at, lasts <= 0 && (flags & 128) != 0 ? q.Ticks : at + lasts, tag.Float( "MinPitch" ), tag.Float( "MaxPitch" ), tag.Float( "PitchSoftness" ), tag.Float( "ConstraintSpeed" ), tag.Float( "MinYaw" ), tag.Float( "MaxYaw" ), tag.Float( "YawSoftness" ), Enabler() ) );
					break;
				case "BranchOutPointTag" or "EvalBranchOutPointTag" or "BufferedBranchOutPointTag" or "BufferedEvalBranchOutPointTag":
					q.Branches.Add( new( at, at + lasts, Named( branch ) ) );
					{ Guid wb = default; for ( var up = tag; up.Valid && wb == default; up = up.Base ) wb = up.Guid( "BlendAsset" ); if ( wb != default && !q.WindowBlends.ContainsKey( Named( branch ) ) && FaithBlend.Read( p, wb ) is { } fb ) q.WindowBlends[Named( branch )] = fb; }
					if ( Named( branch ) == "EndBranch" )
					{
						Guid bg = default; for ( var up = tag; up.Valid && bg == default; up = up.Base ) bg = up.Guid( "BlendAsset" );
						for ( var b = p.Find( bg ); b.Valid; b = b.Base ) if ( b.Float( "BlendTime" ) is > 0 and var bt ) { q.EndBlend = bt; break; }
					}
					break;
				// where a transition may enter this sequence (BranchInWindowTag, field BranchType: LoopInBranch in HangClimb*FastSeq at 26)
				case "BranchInWindowTag": q.BranchIns.Add( new( at, at + lasts, Named( tag.Guid( "BranchType" ) ) ) ); break;
				case "VaultDriverAsset": q.Vault = (tag.Float( "StartFullAlignTick" ), tag.Float( "EndFullAlignTick" ), tag.Float( "ExtraHeightAlignTicks" ), tag.Float( "PostStopBranchTick" )); q.VaultEnd = Named( tag.Guid( "EndPosition" ) ); break;
				case "BoolGameStateTag":
					Guid state = default; for ( var up = tag; up.Valid && state == default; up = up.Base ) state = up.Guid( "ValueAsset" );
					if ( tag.Int( "Value" ) != 0 ) q.States.Add( new( at, lasts <= 0 && (flags & 128) != 0 ? q.Ticks : at + lasts, Named( state ) ) );
					q.BoolSets.Add( (Named( state ), at, lasts <= 0 && (flags & 128) != 0 ? q.Ticks : at + lasts, tag.Int( "Value" ) != 0) );
					break;
				case "FloatGameStateTag":
					Guid value = default; int leave = 0; for ( var up = tag; up.Valid && value == default; up = up.Base ) { value = up.Guid( "ValueAsset" ); if ( value != default ) leave = up.Int( "ResetOnLeave" ); }
					q.FloatLeaves[Named( value )] = leave;
					float to = lasts <= 0 && (flags & 128) != 0 ? q.Ticks : at + lasts;
					// SplineStorageFlags 64: SplineRaw, a byte a tick; 35 (46 tags, ClimbSystem.Ledge.AlignmentWeight of HangCornerInside*Seq among them):
					// Spline holds 8 floats, baked here to the same byte a tick (FaithSequence.BakeCurve); 16: one float (1 in every tag: Value alone)
					var raw = tag.Bytes( "SplineRaw" );
					if ( raw.Length == 0 && tag.Int( "SplineStorageFlags" ) == 35 && tag.Floats( "Spline" ) is { Length: 8 } bz ) raw = FaithSequence.BakeCurve( bz, (int)MathF.Round( to - at ) );
					if ( Named( value ) == "Character.Weight.CameraAim" && tag.Int( "Mode" ) == 1 ) q.CameraAim = (at, tag.Float( "Value" ), raw);
					q.Floats.Add( (Named( value ), at, to, tag.Float( "Value" ), tag.Int( "Mode" ) == 1 ? raw : null) );
					break;
				case "MovementImpactTagAsset" when tag.Int( "TriggerSound" ) == 0: break;   // for an effect or a decal alone (the slides' dust)
				case "MovementImpactTagAsset": q.Marks.Add( (at, lasts > 0 ? at + lasts : at, tag.Int( "ImpactId" ), true) ); break;
				case "FbTagAsset": q.Marks.Add( (at, lasts > 0 ? at + lasts : lasts <= 0 && (flags & 128) != 0 ? q.Ticks : at, tag.Int( "FbTagId" ), false) ); break;
				case "IntegerGameStateTag":
					Guid iv = default; for ( var up = tag; up.Valid && iv == default; up = up.Base ) iv = up.Guid( "ValueAsset" );
					q.IntSets.Add( (Named( iv ), at, tag.Int( "Value" )) );
					break;
			}
		}
	}

	/// <summary>The driver at a tick ("WalkingDriverAsset:WalkingDriver", "CollisionDriverAsset:...", or null).</summary>
	public string DriverAt( float tick ) => Drivers.LastOrDefault( w => tick >= w.From && tick <= w.To )?.What;
	public bool Open( string branch, float tick ) => Branches.Any( w => w.What == branch && tick >= w.From && tick <= w.To );
	public int SteeringAt( float tick ) => Steering.LastOrDefault( w => tick >= w.From && tick <= w.To ) is { } w && int.TryParse( w.What, out int m ) ? m : -1;
}

/// <summary>
/// A blend space whose items are sequences, along one signal (FallBlendSpace and LandAddBlendSpace over Character.MovingAngle): the items'
/// x positions and sequence names, sorted. Weights between the two nearest items along x (both spaces lie on one line, y 0).
/// </summary>
sealed class FaithSequenceLine
{
	public float[] X; public string[] Sequence; public float XInc, XDec; public string Master;
	/// <summary>Along the space's X; along its Y where <paramref name="up"/> says so (UncontrolledSlideBlendSpace: all its items at x 0).</summary>
	public static FaithSequenceLine Read( AntPackage p, string controller, bool up = false )
	{
		var c = p.Find( "SignalBlendSpaceControllerAsset", controller ); if ( !c.Valid ) return null;
		string master = p.Find( c.Guid( "MasterControllerAsset" ) ) is { Valid: true } mc ? (mc.TypeName == "SequenceContainerAsset" ? mc.String( "__name" ) : p.Find( mc.Guid( "SubjectControllerAsset" ) ) is { Valid: true } ms ? ms.String( "__name" ) : null) : null;
		var bs = p.Find( c.Guid( "SubjectControllerAsset" ) ); if ( !bs.Valid ) return null;
		var items = bs.Struct( "VoronoiDiagram" ).Items( "Items" ).Select( i => (X: i.Struct( "Position" ).Float( up ? "y" : "x" ), S: p.Find( i.Guid( "BlendAsset" ) ) is { Valid: true } a ? a.String( "__name" ) : null) ).Where( i => i.S is not null ).OrderBy( i => i.X ).ToArray();
		return new FaithSequenceLine { X = items.Select( i => i.X ).ToArray(), Sequence = items.Select( i => i.S ).ToArray(), XInc = c.Float( up ? "SignalYMaxInc" : "SignalXMaxInc" ), XDec = c.Float( up ? "SignalYMaxDec" : "SignalXMaxDec" ), Master = master };
	}
	public float[] Weights( float x )
	{
		var w = new float[X.Length]; if ( X.Length == 0 ) return w;
		if ( x <= X[0] ) { w[0] = 1; return w; } if ( x >= X[^1] ) { w[^1] = 1; return w; }
		for ( int i = 0; i + 1 < X.Length; i++ ) if ( x >= X[i] && x <= X[i + 1] ) { float u = X[i + 1] > X[i] ? (x - X[i]) / (X[i + 1] - X[i]) : 0; w[i] = 1 - u; w[i + 1] += u; break; }
		return w;
	}
}

/// <summary>Her clips as bone transforms the way her models were built from them, and her blend spaces.</summary>
static class FaithPoses
{
	public sealed class Clip { public string Name; public float Rate; public Transform[][] Frames; public Vector3[] Way; public float[][] Feet; public float Length => (Frames.Length - 1) / Rate;
		/// <summary>The trajectory's height per frame over its start, metres (MotionClip.Lift): the ladder and pipe climbs move her along the line by it.</summary>
		public float[] Rise;
		public float RiseAt( float seconds ) { if ( Rise is not { Length: > 0 } ) return 0; float f = Math.Clamp( seconds * Rate, 0, Rise.Length - 1 ); int k = (int)f, k2 = Math.Min( k + 1, Rise.Length - 1 ); return Rise[k] + (Rise[k2] - Rise[k]) * (f - k); } }
	/// <summary>The foot-plant channels in the order the poses keep them (FaithPoseSum.Feet).</summary>
	public static readonly string[] FootChannels = { "LeftFoot.vel", "LeftFoot.height", "LeftToeBase.vel", "LeftToeBase.height", "RightFoot.vel", "RightFoot.height", "RightToeBase.vel", "RightToeBase.height" };

	static readonly object gate = new();
	static Dictionary<string, Clip> clips; static Dictionary<string, FaithBlendSpace> spaces; static Dictionary<string, FaithSequence> sequences; static Dictionary<string, AntChoices> tables; static Dictionary<string, (float Threshold, string Sequence)[]> choosers; static Dictionary<string, FaithSequenceLine> lines; static Dictionary<string, FaithBlendArray> arrays;
	public static string[] Bones; public static int[] Parents;
	static bool loading;
	/// <summary>What a load reads; a code reload keeps the static tables of an older one, so a newer version reads again.</summary>
	const int Version = 70; static int loaded;
	/// <summary>2026-12-25 (new statics, for the reload): the zip lines (CatalystFaith.Zipline.cs) and the Fall node's table.</summary>
	public static readonly string[] ZipSequences = { "ZiplineStartSeq", "ZiplineIntoWall", "ZiplineStart180LeftSeq", "ZiplineStart180RightSeq" };
	public static readonly string[] GameNodesZip = { "IntoZipline Node", "Zipline Node", "ZiplineIntoWall Node", "IntoZipLineTurn180 Node" };
	public static readonly string[] ZipLines = { "ZiplineBlendSpace" };
	public static readonly string[] FallTables = { "MovementSystem.FallDatabase" };
	public const string ZipSwing = "ZipLineSwing";
	/// <summary>2026-12-22 (new statics, for the reload): the Slide BoostOut node's sequence, the CrouchJump node's chooser's sequences
	/// (CrouchJumpStillChooser), the Ladder and Pipe state-flow nodes themselves (their own tags, for the sound logic's CurrentMove).</summary>
	public static readonly string[] BoostAndCrouchJump = { "SlideBoostOutSeq", "CrouchJump", "CrouchJumpStillSeq", "CrouchJumpNoStandSeq" };
	/// <summary>Swinging round a corner by its pole (CatalystFaith.CornerSwing.cs).</summary>
	public static readonly string[] CornerSwings = { "SwingAroundCornerLeft90Seq", "SwingAroundCornerRight90Seq" };
	public static readonly string[] GameNodesCornerSwing = { "SwingAroundCornerLeft Node", "SwingAroundCornerRight Node" };
	public static readonly string[] GameNodesRailParents = { "Ladder Stateflow Node", "Pipe Stateflow Node" };
	/// <summary>2026-12-24 (new statics, for the reload): the uncontrolled slide's tables, blend space and nodes (CatalystFaith.UncontrolledSlide.cs).</summary>
	public static readonly string[] SlipTables = { "UncontrolleSlideStartDatabase", "UncontrolledSlideEndDatabase" };   // the first is spelled so in the game
	public static readonly string[] SlipLines = { "UncontrolledSlideBlendSpace" };
	public static readonly string[] GameNodesSlip = { "UncontrolledSlideStart Node", "UncontrolledSlide Node", "UncontrolledSlideEnd Node" };
	/// <summary>Her PamplonaFeature's DefaultTrajectoryRotationTimeToAlign (seconds).</summary>
	public static float TiltBack = 0.5f;
	/// <summary>Vault rows whose subject is a random chooser: the entries' sequences (as kept in the sequences) and weights. A new static, for the reload.</summary>
	static Dictionary<string, (string Sequence, float Weight)[]> randomRows;

	/// <summary>The four locomotion nodes of Faith.Locomotion and the blend space each plays.</summary>
	/// <summary>The hang climbs' blend spaces (HangClimbUp / HangClimbDown nodes' choosers; X = ClimbSystem.Ledge.VerticalDistance, Y = Input.LeftStickMagnitude).</summary>
	/// <summary>The hang climbs' tables (a new field: a code reload keeps an edited static array's old contents, user note 2026-12-20).</summary>
	/// <summary>Corners and hanging free (new fields again, for the reload): the inside corners' blend spaces, the outside corners' clip lines,
	/// the free climb's and the free drop's sequences, the free grab's table.</summary>
	public static readonly string[] CornerSpaces = { "HangCornerInsideLeft", "HangCornerInsideRight" };
	public static readonly string[] CornerLines = { "HangClimbOutsideLeft_Blendspace", "HangClimbOutsideRight_Blendspace", "HangClimbOutsideFastLeft_Blendspace", "HangClimbOutsideFastRight_Blendspace", "HangClimbFreeOutsideLeft_Blendspace", "HangClimbFreeOutsideRight_Blendspace" };
	public static readonly string[] FreeSequences = { "HangFreeShimmyLeftSeq", "HangFreeShimmyRightSeq", "HangFreeShimmyLeftFastSeq", "HangFreeShimmyRightFastSeq", "HangFreeEndSeq" };
	public static readonly string[] FreeTables = { "MovementSystem.IntoHangFreeDatabase" };
	public static readonly string[] ClimbTables = { "HangClimbUpLeftDatabase", "HangClimbUpRightDatabase", "HangClimbUpStopDatabase" };
	public static readonly string[] Climbs = { "HangClimb64UpLeft", "HangClimb64UpRight", "HangClimb128UpLeft", "HangClimb128UpRight", "HangClimbDownLeft", "HangClimbDownRight" };
	public static readonly string[] Nodes = { "Locomotion_Forward_SyncPoint_Blend_Space", "Locomotion_ForwardLeft_SyncPoint_Blend_Space", "Locomotion_ForwardRight_SyncPoint_Blend_Space", "Locomotion_Backward_SyncPoint_Blend_Space", "BlendSpaceCrouchLoco" };
	/// <summary>The slide's sequences: Slide Start (CrocuhSlideBlendSpace's middle item), the Slide node's loop, SlideToCrouch.</summary>
	public static readonly string[] Slides = { "CrouchSlideSeq", "CrouchSlideEndSeq", "CrouchSlideToCrouchSeq", "RollPrepareSeq", "CrouchToStandSeq" };
	/// <summary>The crouch's way in and out (StandToCrouch / CrouchToStand nodes): their Character.Weight.SwanNeck tags (a new field, for the reload).</summary>
	public static readonly string[] NeckSequences = { "StandToCrouchSeq", "CrouchToStandSeq" };
	/// <summary>The crouch walk's master (BlendSpaceCrouchLoco, UseMasterControllerForTags): her hands' marks, whichever way she goes.</summary>
	public static readonly string[] CrouchMasters = { "CrouchFwdSeq" };
	/// <summary>The state-flow nodes the mount's states stand for, whose own tags it reads (CurrentMove, EnableMovementEventTags ...): a new field, for the reload.</summary>
	public static readonly string[] GameNodes = { "Locomotion Stateflow Node", "Stand Stateflow Node", "Fwd Node", "FwdLeft Node", "FwdRight Node", "Bwd Node", "Jump Node", "Fall Node",
		"JumpFromSplineOrHang Node", "HeavyLanding Node", "SkillRoll Node", "SkillRollFast Node", "Slide Start Node", "Slide Node", "Crouch Node", "CrouchWalk Node", "Vault Node",
		"Wallrun Node", "WallClimb Node", "Hang Node", "IntoHang Node", "Hangidle Stateflow Node", "HangHeaveUp Node" };
	/// <summary>More nodes (a new field, for the reload): the springboard's.</summary>
	public static readonly string[] GameNodesMore = { "Springboard Node" };
	/// <summary>Nodes read since (a new static: a code reload leaves the older arrays as they were).</summary>
	public static readonly string[] GameNodesCoil = { "Coil Node" };
	/// <summary>The springboard's sequence (VaultSpringboardSeq), a new field for the reload.</summary>
	public static readonly string[] SpringboardSequences = { "VaultSpringboardSeq" };
	/// <summary>The Coil node's sequence.</summary>
	public static readonly string[] CoilSequences = { "JumpCoilSeq" };
	/// <summary>Shift: the dashes' sequences (COMBAT_MAP 3), the sideways dashes' blend items on keyboard (Input.MagnitudeLeftRight is +-1 from
	/// A / D alone: Shift_Run_Left/Right_H90), the speed run's blend space and master clip, and the dash nodes (their tags).</summary>
	public static readonly string[] DashSequences = { "Shift_Run_Start_FwdSeq", "RunDodgeLeft", "RunDodgeRight", "TempDashBackSeq", "DashBackExitSeq", "ShiftStoppedAtLedge", "ShiftRunFwdSeq" };
	public static readonly string[] DashClips = { "Shift_Run_Left_H90", "Shift_Run_Right_H90" };
	public static readonly string[] DashSpaces = { "Shift_Forward_SyncPoint_Blend_Space" };
	/// <summary>The quick turn (Faith.ArmsAndHands): its nodes and QuickTurnChooser's sequences (their windows).</summary>
	/// <summary>The missed attacks (COMBAT_MAP 3e): their tables, nodes, and the locomotion masters whose tags set StandMirroredBool.</summary>
	public static readonly string[] MissTables = { "MeleeMissFlowAttackDatabase", "MeleeMissMoveAttackDatabase" };
	public static readonly string[] GameNodesMiss = { "MeleeMissFlowAttack Node", "MeleeMissMoveEnemy Node" };
	public static readonly string[] LocoMasters = { "Loco_Jog_Fwd", "Loco_Jog_Bwd", "Shift_Loco_Jog_Fwd" };
	public static FaithIntChooser IntChooser( string name ) { lock ( gate ) return name is null ? null : intChoosers?.GetValueOrDefault( name ); }
	/// <summary>The enemies' melee tables (COMBAT_MAP 2c) by Faith's attack kind: 0 flow attack, 1 move attack, 2 combo; and the pairs they come to.</summary>
	public static AntPick MeleeRoot( int kind ) { lock ( gate ) return meleeRoots is { } r && kind >= 0 && kind < r.Length ? r[kind] : null; }
	public static AntPair Pair( string name ) { lock ( gate ) return name is null ? null : meleePairs?.GetValueOrDefault( name ); }
	static AntPick[] meleeRoots; static Dictionary<string, AntPair> meleePairs;
	public static FaithSequence MasterTags( string clip ) { lock ( gate ) return clip is null ? null : masterTags?.GetValueOrDefault( clip ); }
	static Dictionary<string, FaithIntChooser> intChoosers; static Dictionary<string, FaithSequence> masterTags;
	public static readonly string[] GameNodesQuickTurn = { "StartQuickTurn Node", "Turn180 Node" };
	/// <summary>2026-12-21 (new statics, for the reload): the low wall-run's table, the wall-climb's 180 turn and shifts (their clip paths are
	/// read too), and the nodes whose tags these moves and the hang quick turn read.</summary>
	public static readonly string[] WallTables2 = { "WallrunLowDatabase" };
	/// <summary>The ladders' and pipes' signal blend spaces (a master's tags, clips over ClimbSystem.HangYawDegreesFloat; SPLINE_MAP 6).</summary>
	/// <summary>The hang idles' main layers (HangIdle(Right|Left)Layer / HangFreeIdle(Right|Left)Layer, layer 0; FAITH_MAP 2n).</summary>
	/// The ladder's and pipe's rows of the same tables (HangIdle(Ladder|Pipe)(Right|Left)Layer, layer 0; splines/ladder_pipe_idles.txt): the
	/// Faith.LadderIdle(Right|Left) flow - LadderIdlePose*_BlendSpace, LadderSlidePose*_BlendSpace while climbing down - and PipeIdlePose*_BlendSpace,
	/// each over the hang yaw and the spring, no master.
	public static readonly string[] HangSpaces = { "HangIdleRightBlendSpace", "HangIdleLeftBlendSpace", "HangFreePoseRight_BlendSpace", "HangFreePoseLeft_BlendSpace",
		"LadderIdlePoseRight_BlendSpace", "LadderIdlePoseLeft_BlendSpace", "LadderSlidePoseRight_BlendSpace", "LadderSlidePoseLeft_BlendSpace", "PipeIdlePoseRight_BlendSpace", "PipeIdlePoseLeft_BlendSpace",
		"SlideDownBlendSpace" };
	public static readonly string[] RailLines = { "LadderEnterTopSlideRightBlendspace", "LadderEnterTopSlideLeftBlendspace", "LadderEnterTopRightBlendspace", "LadderEnterTopLeftBlendspace",
		"LadderStartSignalBlendSpace", "PipeStartFastBlendSpace", "LadderClimbDownSlow_Blendspace", "PipeTopExitBlendSpace",
		// the hand switches on the line (Ladder / PipeIdle(Right|Left)Switch_Controller, layer 0): clips by the hang yaw at the master's tick
		"LadderIdleSwitchRightToLeft_BlendSpace", "LadderIdleSwitchLeftToRight_BlendSpace", "PipeIdleSwitchRightToLeft_BlendSpace", "PipeIdleSwitchLeftToRight_BlendSpace" };
	/// <summary>The ladder and pipe nodes, for their own tags: the climb, down and idle nodes' spline drivers (OnLadderDriverAlignRotation /
	/// OnPipeDriverAlignRotation over the whole node), steering and camera tags.</summary>
	public static readonly string[] GameNodesRail = { "LadderStart Node", "LadderUp Node", "LadderDown Node", "LadderDownFast Node", "LadderIdle Node", "LadderExitUp Node", "LadderExitDown Node",
		"PipeStart Node", "ClimbUp Node", "PipeIdle Stateflow Node", "PipeExitTop Node", "PipeExitBottom Node" };
	/// <summary>The climbs up (LadderClimbUp_Chooser / PipeClimbUp_Chooser: the fast ones with Unlock.FastClimbLadders / Pipes).</summary>
	public static readonly string[] RailSpaces = { "LadderUpSyncPointBlendSpace", "LadderUpFastSyncPointBlendSpace", "PipeUpSyncPointBlendSpace", "PipeFastUpSyncPointBlendSpace" };
	public static readonly string[] RailTables = { "LadderStartFromTopDatabase", "LadderStartFromBottomOrMiddleDatabase", "PipeStartFromTopDatabase", "PipeStartFromBottomOrMiddleDatabase" };
	public static readonly string[] RailSequences = { "LadderEnterBottomSeq", "LadderClimbHangStartHardSeq", "LadderClimbHangStartHarderSeq", "LadderStartTopBwdSeq", "PipeStartTopSeq",
		"PipeStartTopBwdSeq", "PipeHardStartSeq", "PipeHarderStartSeq", "LadderClimbExitTopSeq", "LadderExitBottomSeq", "LadderExitBottomBackwardsSeq", "PipeExitBottom",
		"PipeExitBottomHangBackwards", "LadderClimbDownFastSeq", "LadderClimbDownSeq", "PipeClimbExitTopSeq" };
	public static readonly string[] WallMoveSequences = { "WallRunVertical180TurnSeq", "WallClimbShiftRight", "WallClimbShiftLeft" };
	public static readonly string[] GameNodesWall = { "WallrunLow Node", "WallClimb180 Node", "WallClimbShiftRight Node", "WallClimbShiftLeftNode", "HangIdleRightQuickTurn Node", "HangIdleLeftQuickTurn Node" };
	public static readonly string[] QuickTurnSequences = { "StandRunTurn180LeftSeq", "StandRunTurn180RightSeq" };
	/// <summary>The FallToDeathLoop node's sequence (its LoopingController); the FallToDeath node's come with FallToDeathBlendspace (Lines).</summary>
	public static readonly string[] DeathFallSequences = { "FallToDeathFwdLoopSeq" };
	/// <summary>Faith.Stand's turn nodes' blend arrays (TurnLeft, TurnRight, StandMirroredTurnLeft, StandMirroredTurnRight).</summary>
	public static readonly string[] StandTurnArrays = { "StandTurnLeft_Blend_Array", "StandTurnRight_Blend_Array", "StandMirroredTurnLeft_Blend_Array", "StandMirroredTurnRight_Blend_Array" };
	public static readonly string[] GameNodesDash = { "StartDash Node", "DashForward Node", "DashForwardSpeed Node", "DashLeft Node", "DashLeftSpeed Node", "DashRight Node", "DashRightSpeed Node", "DashBack Node", "DashBackExit Node", "DashStoppedAtLedge Node", "DashStoppedAtCollision Node" };
	static Dictionary<string, FaithSequence> nodeTags;
	public static FaithSequence GameNode( string name ) { lock ( gate ) return name is null ? null : nodeTags?.GetValueOrDefault( name ); }
	/// <summary>The names of the animation game states the sound logic reads and writes, by their ids (its AntRefs: AssetGuid).</summary>
	public static Dictionary<Guid, string> StateNames;
	/// <summary>
	/// The foot-plant scene op's own step events ("Pamplona Faith Footplant SceneOp": FootSpeedTagThreshold, FootHeightTagThreshold, the
	/// ImpactIds of its LeftFootPlantTag / RightFootPlantTag), see CatalystFaith.Sounds.cs.
	/// </summary>
	public static (float Speed, float Height, int Left, int Right)? FootEvents;
	/// <summary>The logic prefabs of Faith's sounds whose game states are named here.</summary>
	public static readonly string[] SoundLogic = { "sound/logic/faith_movement_audio", "me_sound/character/faith_emotes" };
	/// <summary>
	/// FaithMainLayer's StandSwanNeck (ClipController, Modes 5 = an additive pose clip, 2 frames: the first the identity), as deltas by bone:
	/// only the bones the clip has tracks for (the clip reader fills the others with the bind pose, which is no delta). Its last frame.
	/// </summary>
	public static Transform?[] SwanNeck;

	public static bool Ready { get { lock ( gate ) return clips is not null; } }
	public static Clip Get( string name ) { lock ( gate ) return clips is not null && name is not null && clips.TryGetValue( name, out var c ) ? c : null; }
	public static FaithBlendSpace Space( string name ) { lock ( gate ) return spaces?.GetValueOrDefault( name ); }
	public static FaithSequence Sequence( string name ) { lock ( gate ) return name is null ? null : sequences?.GetValueOrDefault( name ); }

	/// <summary>
	/// A vault row whose subject is a random chooser (VaultOverHighFastRandom): one of its entries by their weights; null for any other row.
	/// The weights are the data's; the draw is ours (the game's random source is not read).
	/// </summary>
	public static FaithSequence RandomRow( string row, Random random )
	{
		lock ( gate )
		{
			if ( row is null || randomRows?.GetValueOrDefault( row ) is not { Length: > 0 } e ) return null;
			float left = (float)random.NextDouble() * e.Sum( x => x.Weight );
			foreach ( var x in e ) if ( (left -= x.Weight) < 0 ) return sequences?.GetValueOrDefault( x.Sequence );
			return sequences?.GetValueOrDefault( e[^1].Sequence );
		}
	}
	public static FaithSequenceLine Line( string name ) { lock ( gate ) return lines?.GetValueOrDefault( name ); }
	/// <summary>A SignalBlendArrayController (Faith.Stand's turns) as read from the package.</summary>
	public static FaithBlendArray StandArray( string name ) { lock ( gate ) return arrays?.GetValueOrDefault( name ); }
	/// <summary>Her PamplonaFeature's default camera constraint (ToolFeatureAsset {d17a0800}): pitch min/max, softness (degrees), speed (radians a second).</summary>
	public static (float MinPitch, float MaxPitch, float Softness, float Speed)? Camera;
	/// <summary>The feature's default yaw range about her body and its softness (DefaultCameraConstraintMin/Max/Softness .y: -90 / 90 / 20).</summary>
	public static (float MinYaw, float MaxYaw, float Softness)? CameraYaw;
	/// <summary>The Slide Start and Slide nodes' own tags (their camera constraints).</summary>
	public static FaithSequence SlideStartNode, SlideNode, HangNode, JumpFromHangNode;
	/// <summary>FaithMainLayer's landing additive (weight Character.Landing.Impact, mask HardLanding = the Camera dof only) and the Fall node's blend space.</summary>
	public static readonly string[] Lines = { "FallToDeathBlendspace", "LandAddBlendSpace", "FallBlendSpace", "HangIdleSwitchRightToLeft_BlendSpace", "HangIdleSwitchLeftToRight_BlendSpace" };
	/// <summary>The Faith.Bar flow: the swings, monkey bars and balance beams (CatalystFaith.Bars.cs), and the node that holds it.</summary>
	public static FaithFlow Bars { get { lock ( gate ) return bars; } }
	static FaithFlow bars; public const string BarNode = "Bar Stateflow Node";
	public static AntChoices Table( string name ) { lock ( gate ) return tables?.GetValueOrDefault( name ); }
	/// <summary>The landing tables the LandConduit's nodes play from: HeavyLanding, SkillRoll (SoftLandingDatabase), SkillRollFast.</summary>
	public static readonly string[] Tables = { "MovementSystem.LandHardDatabase", "SoftLandingDatabase", "SkillRollFastDatabase", "MovementSystem.JumpDatabase", "WallrunDatabase", "MovementSystem.VaultDatabase", "MovementSystem.IntoHangDatabase", "MovementSystem.HangHeaveUpDatabase", "MovementSystem.JumpFromSplineDatabase" };
	/// <summary>The WallClimb node's sequence (the wall-run's come from WallrunDatabase).</summary>
	public static readonly string[] Walls = { "WallRunVerticalSeq", "VaultStopSeq", "HangIdleRightSeq", "HangIdleLeftSeq", "HangEndSeq", "HangIdleSwitchHandsRightToLeftSeq", "HangIdleSwitchHandsLeftToRightSeq",
		"HangLeftJumpOffSeq", "HangRightJumpOffSeq", "HangBackLeftJumpOffSeq", "HangBackRightJumpOffSeq",
		"HangClimbLeftSeq", "HangClimbRightSeq", "HangClimbLeftFastSeq", "HangClimbRightFastSeq", "HangClimb64UpStartSeq", "HangClimb64UpStopRighthandSeq", "HangClimb64UpStopLefthandSeq" };
	/// <summary>
	/// A linear signal chooser a table row can name instead of a sequence (FallingLandRollChooser over Character.SkillrollYawNormalized):
	/// its entries' thresholds and sequences. The entry nearest the signal is taken (the chooser's policy object is not decoded).
	/// </summary>
	public static string Choose( string chooser, float signal )
	{
		lock ( gate ) { if ( choosers?.GetValueOrDefault( chooser ) is not { Length: > 0 } e ) return chooser; return e.OrderBy( x => MathF.Abs( x.Threshold - signal ) ).First().Sequence; }
	}

	/// <summary>Reads them once, off the main thread (the package is read again and let go).</summary>
	public static void Load( CatalystMount host )
	{
		lock ( gate ) { if ( (clips is not null && loaded == Version) || loading ) return; loading = true; }
		_ = GameTask.RunInThreadAsync( () =>
		{
			try
			{
				var fs = host.Frostbite; var skeleton = FaithClips.SkeletonOf( host );
				var package = new AntPackage( fs.Read( fs.Res["animations/antanimations/levels/sp/sp_maincity/sp_maincity_win32_antstate"] ) );
				try { FaithBlends.Read( package ); Log.Info( $"Faith: {FaithBlends.Count} state-flow transitions read for their blends" ); } catch ( Exception e ) { Log.Warning( $"Faith: blends not read: {e.Message}" ); }
				try { FaithDrivers.Read( fs, package ); } catch ( Exception e ) { Log.Warning( $"Faith: drivers not read: {e.Message}" ); } // again, for settings a code reload left empty
				var sp = new Dictionary<string, FaithBlendSpace>(); foreach ( var n in Nodes.Concat( Climbs ).Concat( CornerSpaces ).Concat( DashSpaces ).Concat( RailSpaces ) ) if ( FaithBlendSpace.Read( package, n ) is { } s ) sp[n] = s;
				foreach ( var n in HangSpaces ) if ( FaithBlendSpace.ReadSignal( package, n ) is { } hs ) sp[n] = hs;
				// the bars: the Faith.Bar flow, and whatever its nodes play (CatalystFaith.Bars.cs)
				var bar = FaithFlow.Read( package, "Faith.Bar" ); var barPlays = bar?.Played.Where( x => x.Name is not null ).ToArray() ?? Array.Empty<FaithFlow.Play>(); string[] Barred( FaithFlow.Plays kind ) => barPlays.Where( x => x.Kind == kind ).Select( x => x.Name ).Distinct().ToArray();
				foreach ( var n in Barred( FaithFlow.Plays.Space ) ) if ( FaithBlendSpace.Read( package, n ) is { } bs ) sp.TryAdd( n, bs );
				foreach ( var n in Barred( FaithFlow.Plays.SignalSpace ) ) if ( FaithBlendSpace.ReadSignal( package, n ) is { } bs ) sp.TryAdd( n, bs );
				var barSeqs = Barred( FaithFlow.Plays.Space ).Select( n => sp.GetValueOrDefault( n ) ).Where( s => s is not null ).SelectMany( s => s.Sequence.Append( s.Master ) ).Where( n => n is not null ).Concat( Barred( FaithFlow.Plays.Sequence ) ).Distinct().ToArray();
				FaithRailDriver.Clear();
				var tb = new Dictionary<string, AntChoices>(); foreach ( var t in Tables.Concat( ClimbTables ).Concat( FreeTables ).Concat( MissTables ).Concat( WallTables2 ).Concat( RailTables ).Concat( SlipTables ).Concat( FallTables ).Concat( Barred( FaithFlow.Plays.Table ) ) ) if ( AntChoices.Read( package, t ) is { } c ) tb[t] = c;
				var sq = new Dictionary<string, FaithSequence>(); var ch = new Dictionary<string, (float, string)[]>(); var rr = new Dictionary<string, (string, float)[]>();
				var ln = new Dictionary<string, FaithSequenceLine>(); foreach ( var n in Lines ) if ( FaithSequenceLine.Read( package, n ) is { } l ) ln[n] = l;
				foreach ( var n in CornerLines.Concat( RailLines ).Concat( ZipLines ) ) if ( FaithSequenceLine.Read( package, n ) is { } l2 ) ln[n] = l2;
				foreach ( var n in SlipLines ) if ( FaithSequenceLine.Read( package, n, up: true ) is { } l3 ) ln[n] = l3;
				foreach ( var n in SlipTables.Take( 1 ).SelectMany( t => tb.GetValueOrDefault( t )?.Rows ?? new() ).Select( r => r.Sequence ).Distinct() ) if ( FaithSequence.ReadClip( package, n ) is { } cq ) sq[n] = cq;
				var climbSeqs = Climbs.Concat( CornerSpaces ).Concat( RailSpaces ).Select( n => sp.GetValueOrDefault( n ) ).Where( s => s is not null ).SelectMany( s => s.Sequence.Append( s.Master ) ).Where( n => n is not null )
					.Concat( RailSequences ).Concat( CornerSwings ).Concat( ZipSequences ).Concat( barSeqs ).Concat( RailLines.Concat( SlipLines ).Select( n => ln.GetValueOrDefault( n )?.Master ).Where( n => n is not null ) );
				foreach ( var n in ln.Values.SelectMany( l => l.Sequence ).Concat( Slides ).Concat( BoostAndCrouchJump ).Concat( NeckSequences ).Concat( CrouchMasters ).Concat( SpringboardSequences ).Concat( CoilSequences ).Concat( DashSequences ).Concat( QuickTurnSequences ).Concat( DeathFallSequences ).Concat( Walls ).Concat( WallMoveSequences ).Concat( climbSeqs ).Concat( FreeSequences ).Concat( CornerLines.Select( n => ln.GetValueOrDefault( n )?.Master ).Where( n => n is not null ) ).Distinct() ) if ( FaithSequence.Read( package, n ) is { Cuts.Count: > 0 } q0 ) sq[n] = q0;
				foreach ( var n in tb.Values.SelectMany( t => t.Rows ).Select( r => r.Sequence ).Distinct() )
				{
					if ( sq.ContainsKey( n ) ) continue;
					// a vault row: a VaultControllerAsset whose Subject is the sequence (kept under the row's name)
					var vc = package.Find( "VaultControllerAsset", n );
					if ( vc.Valid && package.Find( vc.Guid( "Subject" ) ) is { Valid: true } subject )
					{
						var rates = (vc.Float( "PreAlignMinimumRatio" ), vc.Float( "PreAlignMaximumRatio" ), vc.Float( "PostAlignMinimumRatio" ), vc.Float( "PostAlignMaximumRatio" ), vc.Float( "MinimumEndSpeed" ), vc.Float( "MaximumEndSpeed" ));
						if ( FaithSequence.Read( package, subject.String( "__name" ) ) is { Cuts.Count: > 0 } vq ) { vq.VaultRates = rates; sq[n] = vq; continue; }
						// a random chooser for the subject (VaultOverHighFastRandom: VaultOverHighFastSeq or VaultOverHighFastMirrorSeq, weights 1 / 1): each
						// entry's sequence with the row's ratios, under "<entry> (<row>)"; the row is drawn by the entries' weights when it is picked
						if ( subject.TypeName == "ChooserControllerAsset" && package.Find( subject.Guid( "PolicyAsset" ) ).TypeName.Contains( "Random" ) )
						{
							var draws = new List<(string, float)>();
							foreach ( var e in subject.Guids( "EntryAssetList" ).Select( package.Find ).Where( e => e.Valid ) )
							{
								Guid cg = default; for ( var up = e; up.Valid && cg == default; up = up.Base ) cg = up.Guid( "ControllerAsset" );
								if ( package.Find( cg ) is not { Valid: true } ec || ec.String( "__name" ) is not { } en ) continue;
								if ( (FaithSequence.Read( package, en ) ?? FaithSequence.ReadMirrored( package, en )) is not { Cuts.Count: > 0 } eq ) continue;
								eq.VaultRates = rates; sq[$"{en} ({n})"] = eq; draws.Add( ($"{en} ({n})", e.TypeName == "RandomChooserEntryAsset" ? e.Float( "Weight" ) : 1) );
							}
							if ( draws.Count > 0 ) { rr[n] = draws.ToArray(); continue; }
						}
					}
					if ( FaithSequence.Read( package, n ) is { Cuts.Count: > 0 } q ) { sq[n] = q; continue; }
					if ( FaithSequence.ReadMirrored( package, n ) is { Cuts.Count: > 0 } mq ) { sq[n] = mq; continue; }
					// a row that is a blend array of whole sequences by a speed (IntoBalanceLandBlendArray over Character.MovingSpeedXZ: 0.1 m/s IntoBalanceLandSeq,
					// 0.24 IntoBalanceLandFwdSeq): taken as the one nearest the speed (the narrow mixture between them, and that its master is always the
					// second one, left out)
					if ( package.Find( "SignalBlendArrayControllerAsset", n ) is { Valid: true } sba )
					{
						var parts = package.Find( sba.Guid( "BlendArray" ) ).Inside( "Items" ).Select( i => (i.Float( "X" ), package.Find( i.Guid( "Clip" ) ) is { Valid: true, TypeName: "SequenceContainerAsset" } ps ? ps.String( "__name" ) : null) ).Where( i => i.Item2 is not null ).ToArray();
						foreach ( var (_, s3) in parts ) if ( !sq.ContainsKey( s3 ) && FaithSequence.Read( package, s3 ) is { Cuts.Count: > 0 } q3 ) sq[s3] = q3;
						if ( parts.Length > 0 ) ch[n] = parts; continue;
					}
					var c = package.Find( "ChooserControllerAsset", n ); if ( !c.Valid ) continue;
					var entries = c.Guids( "EntryAssetList" ).Select( package.Find ).Where( e => e.Valid ).Select( e => (e.Float( "Threshold" ), e.Base.Valid ? package.Find( e.Base.Guid( "ControllerAsset" ) ).String( "__name" ) : null) ).Where( e => e.Item2 is not null ).ToArray();
					ch[n] = entries; foreach ( var (_, s2) in entries ) if ( !sq.ContainsKey( s2 ) && (FaithSequence.Read( package, s2 ) ?? FaithSequence.ReadMirrored( package, s2 )) is { Cuts.Count: > 0 } q2 ) sq[s2] = q2;
				}
				// the missed attacks' integer choosers (PamIntegerChooserPolicy), their sequences mirrored as their MirrorControllers say
				var ic = new Dictionary<string, FaithIntChooser>();
				foreach ( var t in MissTables ) if ( tb.GetValueOrDefault( t ) is { } tt ) foreach ( var r in tt.Rows.Select( r => r.Sequence ).Distinct() ) if ( FaithIntChooser.Read( package, r, sq ) is { } ich ) ic[r] = ich;
				var mt = new Dictionary<string, FaithSequence>(); foreach ( var mc in LocoMasters ) if ( FaithSequence.ReadController( package, "ClipControllerAsset", mc, Math.Max( 1, package.Find( "ClipControllerAsset", mc ).Float( "NumTicks" ) ) ) is { } mtq ) mt[mc] = mtq;
				// the melee pairs (COMBAT_MAP 2b/2c): every one the three melee tables come to, Faith's half as "{key}_Slave"
				var roots = AntPick.ReadRoots( package ); var mp = new Dictionary<string, AntPair>(); var antClips = new Dictionary<(string, string), AntClip>();
				AntClip PairClip( string n, string rig ) { if ( !antClips.TryGetValue( (n, rig), out var c ) ) antClips[(n, rig)] = c = AntClip.Read( package, n, rig ); return c; }
				foreach ( var pn in roots.Where( r => r is not null ).SelectMany( r => r.AllPairs() ).Distinct() )
				{
					var ci = package.Find( "CharacterInteractionControllerAsset", pn ); if ( AntPair.Read( package, ci, PairClip ) is not { } ap ) continue;
					if ( FaithSequence.ReadActor( package, package.Find( ci.Guids( "SlaveControllerAsset" )[0] ), ap.Key + "_Slave" ) is { } half ) { sq[ap.Key + "_Slave"] = half; mp[pn] = ap; }
				}
				// the doors' pairs: read with what the doors themselves need, her halves here
				foreach ( var move in PamAntDrivenMeshPartsEntity.Read( host, package, PairClip )?.Moves.Values.Where( m => m.Pair is not null ) ?? [] )
					if ( FaithSequence.ReadActor( package, package.Find( package.Find( "CharacterInteractionControllerAsset", move.Name ).Guids( "SlaveControllerAsset" )[0] ), move.Pair.Key + "_Slave" ) is { } half ) sq[move.Pair.Key + "_Slave"] = half;
				// the wall-climb's 180 turn and shifts: their trajectory per tick (AntSequences.TrajectoryAt, as a pair's path)
				var barRows = Barred( FaithFlow.Plays.Table ).SelectMany( t => tb.GetValueOrDefault( t )?.Rows ?? new() ).Select( r => r.Sequence ).SelectMany( n => ch.TryGetValue( n, out var e ) ? e.Select( x => x.Item2 ) : new[] { n } );
				var onBar = barSeqs.Concat( barRows ).ToHashSet();
				// on a bar only the motion of each piece counts: where the next clip begins elsewhere than the last one ended, the way goes on from there
				void Join( (float X, float Y, float Z, float Facing)[] path, List<ClipCut> cuts )
				{
					var starts = cuts.Select( c => c.At * 2 ).Where( a => a > 0.01f ).OrderBy( a => a ).ToList(); if ( starts.Count == 0 ) return;
					var raw = path.ToArray();
					for ( int t = 1; t < path.Length; t++ )
					{
						var (from, to) = (raw[t - 1], raw[t]);
						if ( starts.Any( a => a > t - 1 + 0.01f && a <= t + 0.01f ) ) from = t + 1 < raw.Length ? (2 * to.X - raw[t + 1].X, 2 * to.Y - raw[t + 1].Y, 2 * to.Z - raw[t + 1].Z, 2 * to.Facing - raw[t + 1].Facing) : to;
						float turn = path[t - 1].Facing - from.Facing, a = turn * MathF.PI / 180, dx = to.X - from.X, dy = to.Y - from.Y;
						path[t] = (path[t - 1].X + dx * MathF.Cos( a ) - dy * MathF.Sin( a ), path[t - 1].Y + dx * MathF.Sin( a ) + dy * MathF.Cos( a ), path[t - 1].Z + to.Z - from.Z, to.Facing + turn);
					}
				}
				foreach ( var n in WallMoveSequences.Concat( RailSequences ).Concat( CornerSwings ).Concat( ZipSequences ).Concat( barSeqs ).Concat( barRows ).Concat( RailLines.Select( n => ln.GetValueOrDefault( n )?.Master ).Where( n => n is not null ) ).Concat( RailSpaces.Select( n => sp.GetValueOrDefault( n )?.Master ).Where( n => n is not null ) ).Distinct() )
					if ( sq.GetValueOrDefault( n ) is { } wq )
					{
						var wcuts = AntSequences.CutsOf( package, n ); int wn = Math.Max( 2, (int)MathF.Ceiling( wq.Ticks ) + 1 ); var path = new (float, float, float, float)[wn];
						for ( int t = 0; t < wn; t++ ) if ( AntSequences.TrajectoryAt( wcuts, t, c => PairClip( c, "Faith" ) ) is { } at ) path[t] = (at.Position.X, at.Position.Y, at.Position.Z, at.Yaw + 90);
						if ( onBar.Contains( n ) ) Join( path, wcuts );
						wq.Path = path;
					}
				var ar = new Dictionary<string, FaithBlendArray>(); foreach ( var n in StandTurnArrays ) if ( FaithBlendArray.Read( package, n ) is { } ba ) ar[n] = ba;
				var names = sp.Values.SelectMany( s => s.Clip ).Concat( new[] { FaithClips.Stand, FaithClips.Stand + FaithMirror.Suffix } ).Concat( ar.Values.SelectMany( a => a.Items.Select( i => i.Clip ) ) ).Concat( DashClips ).Concat( FaithClips.Air ).Concat( sq.Values.SelectMany( q => q.Cuts ).Select( c => c.Clip ) ).Concat( ln.Values.SelectMany( l => l.Sequence ) ).Where( n => n is not null ).Distinct(); // the hang switches' lines name clips
				var read = new Dictionary<string, Clip>();
				foreach ( var n in names )
				{
					bool mirrored = n.EndsWith( FaithMirror.Suffix ); string source = mirrored ? n[..^FaithMirror.Suffix.Length] : n;
					if ( MotionClip.Read( package, source, "Faith", skeleton ) is not { } m || m.Frames.Length == 0 ) continue;
					var frames = mirrored ? FaithMirror.Frames( m.Frames, skeleton.Bones ) : m.Frames;
					read[n] = new Clip
					{
						Name = n, Rate = m.FrameRate, Frames = frames.Select( f => f.Select( CatalystLevel.ToTransform ).Select( t => t.WithScale( 1 ) ).ToArray() ).ToArray(),
						// her way through the clip, metres: the clip's Z ahead and X to the left are s&box's x and y (mirrored: to the right, see FaithMirror)
						Way = m.Way?.Select( w => new Vector3( w.Z, mirrored ? -w.X : w.X, 0 ) ).ToArray(), Rise = m.Lift,   // the trajectory's height (MotionClip.Lift; Way keeps it out)
						// the foot-plant channels; mirrored, each from its partner (LeftFoot.vel <- RightFoot.vel: the float DOFs swap by the same names)
						Feet = m.Numbers is { } nums && FootChannels.All( nums.ContainsKey ) ? FootChannels.Select( c => nums[mirrored ? FaithMirror.PartnerName( c, nums.Keys ) : c] ).ToArray() : null,
					};
				}
				// the trajectory is the character: the engine plays a clip's trajectory as motion, not as pose, and clips do not agree on its
				// orientation (Loco_Stand_360 has AITrajectory turned +90 deg about up, the locomotion and landing clips -90), so every clip gets
				// the locomotion master's (Loco_Jog_Fwd, frame 0) Reference and AITrajectory
				int trajectory = Array.IndexOf( skeleton.Bones, "AITrajectory" ), reference = Array.IndexOf( skeleton.Bones, "Reference" );
				if ( read.TryGetValue( "Loco_Jog_Fwd", out var master ) )
					foreach ( var c in read.Values ) foreach ( var f in c.Frames ) { if ( trajectory >= 0 && trajectory < f.Length ) f[trajectory] = master.Frames[0][trajectory]; if ( reference >= 0 && reference < f.Length ) f[reference] = master.Frames[0][reference]; }
				// StandSwanNeck: Neck, Neck1 and Head bent forward, CameraJoint 19.5 cm ahead and 2.7 cm down (the game's frame) at its last frame
				// the hang / ladder / pipe idles' additive layers (CatalystFaith.Additive.cs)
				try { FaithAdditive.Read( package, skeleton.Bones ); FaithAdditive.ReadNamed( package, skeleton.Bones, barPlays.Select( x => x.Mask ), barPlays.Where( x => x.Additive && x.Kind == FaithFlow.Plays.Clip ).Select( x => x.Name ).Append( ZipSwing ) ); } catch ( Exception e ) { Log.Warning( $"Faith: additive layers not read: {e.Message}" ); }
				Transform?[] swan = null;
				if ( AntClip.Read( package, "StandSwanNeck", "Faith" ) is { Frames: > 0 } sw )
				{
					swan = new Transform?[skeleton.Bones.Length]; int last = sw.Frames - 1;
					for ( int b = 0; b < skeleton.Bones.Length; b++ )
					{
						var rq = sw.Rotation( skeleton.Bones[b], last ); var tv = sw.Translation( skeleton.Bones[b], last ); if ( rq is null && tv is null ) continue;
						var dm = System.Numerics.Matrix4x4.CreateFromQuaternion( rq ?? System.Numerics.Quaternion.Identity ); dm.Translation = tv ?? System.Numerics.Vector3.Zero;
						swan[b] = CatalystLevel.ToTransform( dm ).WithScale( 1 );
					}
				}
				var nt = new Dictionary<string, FaithSequence>(); foreach ( var n in GameNodes.Concat( GameNodesMore ).Concat( GameNodesCoil ).Concat( GameNodesDash ).Concat( GameNodesQuickTurn ).Concat( GameNodesMiss ).Concat( GameNodesWall ).Concat( GameNodesRail ).Concat( GameNodesRailParents ).Concat( GameNodesSlip ).Concat( GameNodesCornerSwing ).Concat( GameNodesZip ) ) if ( FaithSequence.ReadNode( package, n ) is { } nq ) nt[n] = nq;
				if ( FaithSequence.ReadNode( package, BarNode ) is { } barOuter ) nt[BarNode] = barOuter;
				foreach ( var n in bar?.Nodes ?? new() ) if ( FaithSequence.ReadNode( package, n.Key ) is { } bn ) nt.TryAdd( n.Name, bn );
				// the Shift speed run's master clip (ShiftFwdRunLayer's SyncPoint blend space, MasterLength 28): its windows and its own DashDriver
				if ( FaithSequence.ReadController( package, "ClipControllerAsset", "Shift_Loco_Jog_Fwd", 28 ) is { } shiftMaster ) sq["Shift_Loco_Jog_Fwd"] = shiftMaster;
				// the sound logic's game states, by the ids its Read / Write entries hold
				var stateNames = new Dictionary<Guid, string>();
				foreach ( var logic in SoundLogic )
					if ( fs.ReadEbx( logic ) is { } lp )
						foreach ( var o in lp.Objects.Where( o => o?.Type is not null && o.Type.EndsWith( "GameState" ) && (o.Type.StartsWith( "Read" ) || o.Type.StartsWith( "Write" )) ) )
							if ( (o["GameState"] as EbxObject)?["AssetGuid"] is Guid gid && !stateNames.ContainsKey( gid ) && package.Export( gid ) is { Valid: true } st ) stateNames[gid] = st.String( "__name" );
				(float, float, int, int)? footEvents = null;
				var plantOp = package.Find( "PamplonaFootplantSceneOpAsset", "Pamplona Faith Footplant SceneOp" );
				if ( plantOp.Valid ) footEvents = (plantOp.Float( "FootSpeedTagThreshold" ), plantOp.Float( "FootHeightTagThreshold" ), package.Find( plantOp.Guid( "LeftFootPlantTag" ) ).Int( "ImpactId" ), package.Find( plantOp.Guid( "RightFootPlantTag" ) ).Int( "ImpactId" ));
				var feature = package.Find( "PamplonaFeatureAsset", "ToolFeatureAsset@d17a0800" );
				var camera = feature.Valid && feature.Float( "DefaultCameraConstraintSpeed" ) > 0 ? ((float, float, float, float)?)(feature.Struct( "DefaultCameraConstraintMin" ).Float( "x" ), feature.Struct( "DefaultCameraConstraintMax" ).Float( "x" ), feature.Struct( "DefaultCameraConstraintSoftness" ).Float( "x" ), feature.Float( "DefaultCameraConstraintSpeed" )) : null;
				var slideStart = FaithSequence.ReadNode( package, "Slide Start Node" ); var slideNode = FaithSequence.ReadNode( package, "Slide Node" );
				var hangNode = FaithSequence.ReadNode( package, "Hang Node" ); var jumpFromHang = FaithSequence.ReadNode( package, "JumpFromSplineOrHang Node" );
				var cameraYaw = feature.Valid ? ((float, float, float)?)(feature.Struct( "DefaultCameraConstraintMin" ).Float( "y" ), feature.Struct( "DefaultCameraConstraintMax" ).Float( "y" ), feature.Struct( "DefaultCameraConstraintSoftness" ).Float( "y" )) : null;
				if ( feature.Valid ) TiltBack = feature.Float( "DefaultTrajectoryRotationTimeToAlign" );
				lock ( gate ) { meleeRoots = roots; meleePairs = mp; intChoosers = ic; masterTags = mt; SwanNeck = swan; nodeTags = nt; StateNames = stateNames; FootEvents = footEvents; Camera = camera; CameraYaw = cameraYaw; SlideStartNode = slideStart; SlideNode = slideNode; HangNode = hangNode; JumpFromHangNode = jumpFromHang; loaded = Version; bars = bar; spaces = sp; sequences = sq; randomRows = rr; tables = tb; choosers = ch; lines = ln; arrays = ar; clips = read; Bones = skeleton.Bones; Parents = skeleton.Parents; }
			}
			catch ( Exception e ) { Log.Warning( $"Faith: poses not read: {e}" ); }
			finally { lock ( gate ) loading = false; }
		} );
	}
}

/// <summary>Bone transforms (each relative to its parent) that can be added up with weights.</summary>
sealed class FaithPoseSum
{
	public readonly Vector3[] Move; public readonly System.Numerics.Vector4[] Turn; public float Weight;
	/// <summary>The foot-plant channels (FaithPoses.FootChannels), blended with the clips that carry them.</summary>
	public readonly float[] Feet = new float[8]; public float FeetWeight;
	public FaithPoseSum( int bones ) { Move = new Vector3[bones]; Turn = new System.Numerics.Vector4[bones]; }
	public void Clear() { Array.Clear( Move ); Array.Clear( Turn ); Weight = 0; Array.Clear( Feet ); FeetWeight = 0; }
	/// <summary>A foot-plant channel; 1 (not planted) where no clip shown carries them.</summary>
	public float Foot( int c ) => FeetWeight > 0 ? Feet[c] / FeetWeight : 1;

	/// <summary>Adds a clip at a time (seconds, wrapped if it loops) with a weight.</summary>
	public void Add( FaithPoses.Clip clip, float time, bool loops, float w )
	{
		if ( clip is null || w <= 0 ) return;
		int n = clip.Frames.Length; float f = time * clip.Rate;
		if ( loops && n > 1 ) { f %= n - 1; if ( f < 0 ) f += n - 1; } else f = Math.Clamp( f, 0, n - 1 );
		int i = Math.Min( (int)f, n - 1 ), j = Math.Min( i + 1, n - 1 ); float u = f - i;
		var a = clip.Frames[i]; var b = clip.Frames[j]; int bones = Math.Min( Move.Length, a.Length );
		for ( int k = 0; k < bones; k++ )
		{
			Move[k] += Vector3.Lerp( a[k].Position, b[k].Position, u ) * w;
			var q = Rotation.Slerp( a[k].Rotation, b[k].Rotation, u ); var v = new System.Numerics.Vector4( q.x, q.y, q.z, q.w );
			if ( Weight > 0 && System.Numerics.Vector4.Dot( v, Turn[k] ) < 0 ) v = -v; // the same hemisphere as what is there already
			Turn[k] += v * w;
		}
		if ( clip.Feet is { } fc )
		{
			for ( int c = 0; c < 8 && c < fc.Length; c++ ) { var ch = fc[c]; float va = ch[Math.Min( i, ch.Length - 1 )], vb = ch[Math.Min( j, ch.Length - 1 )]; Feet[c] += (va + (vb - va) * u) * w; }
			FeetWeight += w;
		}
		Weight += w;
	}

	/// <summary>Adds another sum with a weight (its own weights made to 1 first).</summary>
	public void Add( FaithPoseSum other, float w )
	{
		if ( other is null || other.Weight <= 0 || w <= 0 ) return; float k0 = w / other.Weight;
		for ( int k = 0; k < Move.Length; k++ )
		{
			Move[k] += other.Move[k] * k0; var v = other.Turn[k] * k0;
			if ( Weight > 0 && System.Numerics.Vector4.Dot( v, Turn[k] ) < 0 ) v = -v;
			Turn[k] += v;
		}
		for ( int c = 0; c < 8; c++ ) Feet[c] += other.Feet[c] * k0;
		FeetWeight += other.FeetWeight * k0;
		Weight += w;
	}

	public Transform Local( int b )
	{
		if ( Weight <= 0 ) return new Transform( Vector3.Zero, Rotation.Identity );
		var v = Turn[b]; float len = v.Length(); var q = len > 1e-6f ? new Rotation( v.X / len, v.Y / len, v.Z / len, v.W / len ) : Rotation.Identity;
		return new Transform( Move[b] / Weight, q );
	}
}

/// <summary>
/// ANT's mirror of a pose (traced 2026-12-20, COMBAT_MAP 3e): the rig pairs its DOFs by name at load (0x142c2aaf0: a name starting, case
/// left alone, with "right", "r" or "ik_joint_right" is paired with the one named "left" / "l" / "ik_joint_left" plus the rest, else itself)
/// and gives each a mirror type (0x142c2c730: wep_root and camerabase 10, camerajoint 36, else 9). Playing mirrored (0x142bd0d10), joint
/// after joint from the one after the trajectory joint (SkeletonAsset TrajJointIndex 1: Reference and AITrajectory are left), each takes its
/// partner's scale, its rotation times the sign vector of its type's low three bits and its translation times that of the next three
/// (tables 0x1423bd0f0 / 0x1423bd120, read from the running game: rotation (-1,-1,1,1), (-1,1,-1,1), (1,-1,-1,1); translation (1,1,-1),
/// (1,-1,1), (-1,1,1), by log2). Checked offline (evprobe antmirror): Shift_Run_Left_H90 mirrored against Shift_Run_Right_H90, the hips 158 ->
/// 15 deg, the arms 84 -> 12-16 deg, the fingers 41 -> 1 deg, CameraJoint 7.6 -> 0.8 deg.
/// INFERRED: the root's way through the clip is mirrored across her sideways axis (the trajectory joint is left by the joint loop; where its
/// motion is mirrored is not located; in the trajectory's frame, forward X and sideways Z, the type-9 rule turns the sideways part over).
/// </summary>
/// <summary>
/// A SignalBlendArrayControllerAsset: its BlendArray's items (a clip - a ClipController, or a MirrorController of one: the clip mirrored - at a
/// position X, played to EndTime ticks) over Min..Max, and the signal's damping. Faith.Stand's turns (read 2026-12-21).
/// </summary>
sealed class FaithBlendArray
{
	public string Name; public float Min, Max, Damping;
	public (string Clip, float X, float EndTime)[] Items = System.Array.Empty<(string, float, float)>();
	public static FaithBlendArray Read( AntPackage p, string name )
	{
		var c = p.Find( "SignalBlendArrayControllerAsset", name ); if ( !c.Valid ) return null;
		var a = p.Find( c.Guid( "BlendArray" ) ); if ( !a.Valid ) return null;
		string ClipOf( AntPackage.Item it )
		{
			if ( !it.Valid ) return null;
			if ( it.TypeName == "MirrorController" ) { var inner = ClipOf( p.Find( it.Guid( "ControllerAsset" ) ) ); return inner is null ? null : inner + FaithMirror.Suffix; }
			if ( it.TypeName != "ClipControllerAsset" ) return null;
			string n = it.String( "__name" ); return p.Twice( "ClipControllerAsset", n ) ? AntPackage.Exact( n, it.Guid( "__guid" ) ) : n;
		}
		var items = a.Inside( "Items" ).Select( i => (ClipOf( p.Find( i.Guid( "Clip" ) ) ), i.Float( "X" ), i.Float( "EndTime" )) ).Where( i => i.Item1 is not null ).OrderBy( i => i.Item2 ).ToArray();
		return items.Length == 0 ? null : new FaithBlendArray { Name = name, Min = a.Float( "Min" ), Max = a.Float( "Max" ), Damping = c.Float( "PositiveDamping" ), Items = items };
	}
	/// <summary>The items' weights at x (clamped to Min..Max): straight between the two around it.</summary>
	public float[] Weights( float x )
	{
		var w = new float[Items.Length]; x = Math.Clamp( x, Math.Min( Min, Max ), Math.Max( Min, Max ) );
		if ( Items.Length == 1 || x <= Items[0].X ) { w[0] = 1; return w; }
		for ( int i = 1; i < Items.Length; i++ )
			if ( x <= Items[i].X ) { float span = Items[i].X - Items[i - 1].X; float u = span > 1e-6f ? (x - Items[i - 1].X) / span : 1; w[i - 1] = 1 - u; w[i] = u; return w; }
		w[^1] = 1; return w;
	}
}

static class FaithMirror
{
	public const string Suffix = "|mirror";
	static readonly string[] Right = { "right", "r", "ik_joint_right" }, Left = { "left", "l", "ik_joint_left" };
	static readonly float[][] RotSigns = { new[] { -1f, -1, 1, 1 }, new[] { -1f, 1, -1, 1 }, new[] { 1f, -1, -1, 1 } };
	static readonly float[][] TransSigns = { new[] { 1f, 1, -1 }, new[] { 1f, -1, 1 }, new[] { -1f, 1, 1 } };

	/// <summary>The partner's name among these, by the prefix rule; the name itself when there is none.</summary>
	public static string PartnerName( string name, IEnumerable<string> all )
	{
		for ( int g = 0; g < 2; g++ )
			for ( int k = 0; k < 3; k++ )
			{
				var pre = (g == 0 ? Right : Left)[k]; if ( !name.StartsWith( pre, StringComparison.OrdinalIgnoreCase ) ) continue;
				var other = (g == 0 ? Left : Right)[k] + name[pre.Length..];
				return all.FirstOrDefault( x => string.Equals( x, other, StringComparison.OrdinalIgnoreCase ) ) ?? name;
			}
		return name;
	}

	static int Type( string n ) => n.Equals( "wep_root", StringComparison.OrdinalIgnoreCase ) || n.Equals( "camerabase", StringComparison.OrdinalIgnoreCase ) ? 10 : n.Equals( "camerajoint", StringComparison.OrdinalIgnoreCase ) ? 36 : 9;
	static int Log2( int v ) => v >= 4 ? 2 : v >= 2 ? 1 : 0;

	/// <summary>A clip's frames (Frostbite local transforms, skeleton order) mirrored.</summary>
	public static System.Numerics.Matrix4x4[][] Frames( System.Numerics.Matrix4x4[][] frames, string[] bones )
	{
		var partner = new int[bones.Length];
		for ( int i = 0; i < bones.Length; i++ ) { var pn = PartnerName( bones[i], bones ); partner[i] = Array.IndexOf( bones, pn ); if ( partner[i] < 0 ) partner[i] = i; }
		var result = new System.Numerics.Matrix4x4[frames.Length][];
		for ( int f = 0; f < frames.Length; f++ )
		{
			var src = frames[f]; var dst = result[f] = src.ToArray();
			for ( int i = 0; i < bones.Length && i < src.Length; i++ )
			{
				if ( bones[i] is "Reference" or "AITrajectory" ) continue;
				int p = partner[i] < src.Length ? partner[i] : i, t = Type( bones[i] ); var rs = RotSigns[Log2( t & 7 )]; var ts = TransSigns[Log2( t >> 3 )];
				if ( !System.Numerics.Matrix4x4.Decompose( src[p], out var sc, out var q, out var tr ) ) continue;
				var qm = System.Numerics.Quaternion.Normalize( new System.Numerics.Quaternion( q.X * rs[0], q.Y * rs[1], q.Z * rs[2], q.W * rs[3] ) );
				var m = System.Numerics.Matrix4x4.CreateScale( sc ) * System.Numerics.Matrix4x4.CreateFromQuaternion( qm );
				m.Translation = new System.Numerics.Vector3( tr.X * ts[0], tr.Y * ts[1], tr.Z * ts[2] );
				dst[i] = m;
			}
		}
		return result;
	}
}

/// <summary>
/// A ChooserController with a PamIntegerChooserPolicy (the missed attacks', COMBAT_MAP 3e): its entries' sequences in order (mirrored as a
/// MirrorController around the chooser or an entry says), and the policy: the pick is the integer state's value, which then moves by
/// AutoIncrementSetting (1 up, 2 down) and wraps by IndexingMode (0 modulo the entries, 1 clamped) - 0x142f394d0, traced 2026-12-20.
/// </summary>
sealed class FaithIntChooser
{
	public string[] Entries; public string Counter; public int Increment, Indexing;

	public string Choose( ref int value )
	{
		int n = Entries.Length; if ( n == 0 ) return null;
		int pick = value, next = value + (Increment == 1 ? 1 : Increment == 2 ? -1 : 0);
		if ( Indexing == 0 ) { pick = (int)((uint)pick % (uint)n); next = (int)((uint)next % (uint)n); }
		else if ( Indexing == 1 ) { pick = Math.Clamp( pick, 0, n - 1 ); next = Math.Clamp( next, 0, n - 1 ); }
		value = next; return pick >= 0 && pick < n ? Entries[pick] : null;
	}

	/// <summary>The chooser named (or a MirrorController around one); its entries' sequences read into the table, mirrored ones under "name|mirrored".</summary>
	public static FaithIntChooser Read( AntPackage p, string name, Dictionary<string, FaithSequence> sequences )
	{
		bool mirror = false; var ch = p.Find( "ChooserControllerAsset", name );
		if ( !ch.Valid && p.Find( "MirrorController", name ) is { Valid: true } mc ) { ch = p.Find( mc.Guid( "ControllerAsset" ) ); mirror = true; }
		if ( !ch.Valid || ch.TypeName != "ChooserControllerAsset" ) return null;
		var pol = p.Find( ch.Guid( "PolicyAsset" ) ); if ( !pol.Valid || pol.TypeName != "PamIntegerChooserPolicyAsset" ) return null;
		var keys = new List<string>();
		foreach ( var e in ch.Guids( "EntryAssetList" ).Select( p.Find ).Where( e => e.Valid ) )
		{
			Guid cg = default; for ( var up = e; up.Valid && cg == default; up = up.Base ) cg = up.Guid( "ControllerAsset" );
			if ( Resolve( p, cg, mirror, sequences ) is { } k ) keys.Add( k );
		}
		return new FaithIntChooser { Entries = keys.ToArray(), Counter = p.Find( pol.Guid( "IntegerValueAsset" ) ) is { Valid: true } iv ? iv.String( "__name" ) : null, Increment = pol.Int( "AutoIncrementSetting" ), Indexing = pol.Int( "IndexingMode" ) };
	}

	static string Resolve( AntPackage p, Guid g, bool mirror, Dictionary<string, FaithSequence> sequences )
	{
		var it = p.Find( g ); if ( !it.Valid ) return null; string n = it.String( "__name" );
		if ( it.TypeName == "MirrorController" ) return Resolve( p, it.Guid( "ControllerAsset" ), !mirror, sequences );
		if ( it.TypeName != "SequenceContainerAsset" ) return null;
		string key = mirror ? n + "|mirrored" : n;
		if ( !sequences.ContainsKey( key ) && FaithSequence.Read( p, n, mirror ) is { Cuts.Count: > 0 } q ) { q.Name = key; sequences[key] = q; }
		return sequences.ContainsKey( key ) ? key : null;
	}
}
