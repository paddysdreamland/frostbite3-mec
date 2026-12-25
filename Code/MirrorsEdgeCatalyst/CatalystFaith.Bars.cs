using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Swinging from bars, hanging along them (the monkey bars) and walking on beams: the Bar Stateflow Node (traced 2026-12-24, C:/FrostbitePort/
// reference/faith_map/splines/SPLINE_MAP.md 10). The node holds a flow of its own, Faith.Bar, with 44 nodes; its nodes, conditions, branch windows
// and ways are stepped here as the data has them (FaithFlow), so this file is only what that flow asks for:
// - the queries: SplineSystem.Forward 0.3 m round a point 0.4 m ahead and 1.8 m up, SplineSystem.Floor 0.5 m round one 0.5 m ahead at her feet;
//   the nearest line of any kind wins, one past its end is dropped; on a bar the nodes' own ones (BarQueries);
// - the game states its conditions read (BarState) and its tables pick by (BarNumber);
// - the spline drivers: Into (the Connect joint, or she, onto the line by the window's weight), Follow (along the line by the clip's own
//   motion, clamped a little before its ends), the falling drivers of the jumps up from a beam; in ticks without one the clip's own motion;
// - the beam's wobble (kernel 8c7c0800) and its layers.
// Ways out, after the inner flow's own: Fall on Ctrl pressed (BarRelease) or without the line, Locomotion at an end with a floor (JumpOutBar), the
// jump off (JumpOutSwing: Space held with the stick, JumpOutBar: Space pressed), its sequence and driver from MovementSystem.JumpFromSplineDatabase.
// INFERRED: the inner flow's ways before the outer node's; the 50 ticks' cooldown after leaving holds for the line she left. Ours: she is put
// where the drivers want her, through what is in the way, as those drivers have no collision (OnBarDriver alone is swept).
public sealed partial class CatalystFaithMode
{
	FaithFlow.Node bar; CatalystRails.Line barLine, barLeft; float barLeftTicks;
	FaithSequence barSeq; FaithBlendSpace barSpace; FaithFlow.Play[] barLayers = Array.Empty<FaithFlow.Play>(); bool barLoops, barFirst;
	/// <summary>The tick in what plays (a space: in its master), the ticks in the node, a space's cycle and its two limited signals, the lean's.</summary>
	float barTick, barNodeTicks, barCycle, barX, barY, barLeanX, barLeanY;
	/// <summary>Where the drivers have her, her trajectory's yaw, the speed she came with (m/s).</summary>
	Vector3 barPlace, barVelocity; float barYaw;
	FaithSequence.Window barDriver; FaithRailDriver.Setting barSet; Vector3 barJoint0; Rotation barTurn0 = Rotation.Identity; float barYaw0, barT, barMin, barMax; bool barFlip; FaithArc barArc;
	/// <summary>SplineSystem.Active.CannotMoveDir: which way the line's end stops her.</summary>
	string barCannot; float barWobble; string barNote = "-";

	/// <summary>What a spline query of the bars found: the line, its nearest point, the distance.</summary>
	readonly record struct BarFound( CatalystRails.Line Line, Vector3 Point, float Distance ) { public GameSplineType Type => Line.Spline.SplineType; }
	BarFound? barForward, barFloor;

	const GameSplineType BarKinds = GameSplineType.Swing | GameSplineType.Balance;

	/// <summary>A query `ahead` and `up` of a place, along her look (metres): the nearest line, if it is a bar, a beam or a zip line.</summary>
	BarFound? FindBar( Vector3 at, float ahead, float up, float radius, CatalystRails.Line skip )
	{
		var centre = at + Rotation.FromYaw( Controller.EyeAngles.yaw ) * new Vector3( ahead, 0, up ) * Metre;
		if ( PamGameSplineEntity.Nearest( Scene, centre, radius * Metre, BarKinds | GameSplineType.Zipline | GameSplineType.SwingAround, skip?.Spline ) is not { } hit || (hit.Line.Spline.SplineType & (BarKinds | GameSplineType.Zipline)) == 0 ) return null;
		if ( hit.Line.Path is not null ? !ZipReach( at, hit ) : hit.T < 0 || hit.T > 1 ) return null;
		if ( NearestLine( centre, radius * Metre, true, true, null ) is { } rail && rail.Distance < hit.Distance - 0.001f * Metre ) return null;
		return new BarFound( hit.Line, hit.Point, hit.Distance );
	}

	/// <summary>The two queries as every node outside the bars runs them; `hanging`: from a ledge the forward one looks 1.4 m up first.</summary>
	void BarSeek( Vector3 here, bool hanging = false )
	{
		var skip = barLeftTicks > 0 ? barLeft : null;
		barForward = (hanging ? FindBar( here, 0.4f, 1.4f, 0.3f, skip ) : null) ?? FindBar( here, 0.4f, 1.8f, 0.3f, skip ); barFloor = FindBar( here, 0.5f, 0, 0.5f, skip );
	}

	/// <summary>The nodes' own queries on a bar (QueryTaskTags; the outer node turns the two usual ones off): what a node does not ask for stays as it was.</summary>
	void BarQueries()
	{
		string n = bar.Name; var at = barPlace;
		if ( n is "BalanceWalk Node" or "BalanceTurned Node" or "IntoBalanceTurned Node" || n.StartsWith( "BalanceWalkFail" ) ) { barFloor = FindBar( at, 1.5f, 0, 0.5f, barLine ); barForward = FindBar( at, 1.5f, 1.8f, 0.5f, barLine ); }
		else if ( n.StartsWith( "Monkey" ) ) { barFloor = FindBar( at, 0, -0.5f, 0.5f, barLine ); barForward = null; }
		else if ( n is "JumpUpBalancewalkToBar Node" or "JumpTurnedToSwing Node" ) barForward = FindBar( at, 0, 2.3f, 0.5f, barLine );
		else if ( n is "Swing Node" or "SwingIdle Node" || n.StartsWith( "IntoSwing" ) ) barForward = FindBar( at, 1.5f, 1.8f, 0.5f, barLine );
	}

	/// <summary>A line's Facing for her (|dot(its direction, her look)| under 0.707: Swing, across it; else Monkey, along it).</summary>
	bool Across( BarFound? f ) => f is { } b && MathF.Abs( Vector3.Dot( b.Line.Tangent, Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward ) ) < 0.707f;
	static bool OfType( BarFound? f, GameSplineType type ) => f is { } b && b.Type == type;
	static bool IsBar( BarFound? f ) => f is { } b && (b.Type & BarKinds) != 0;

	/// <summary>A game state of the flow's conditions; one that is not known is said once and off.</summary>
	bool BarState( string name )
	{
		var move = held.Move; float look = Wrap( Controller.EyeAngles.yaw - barYaw );
		switch ( name )
		{
			case "Constant.False": return false;
			case "SplineSystem.Forward.Facing_Swing": return barForward is not null && Across( barForward );
			case "SplineSystem.Forward.Facing_Monkey": return barForward is not null && !Across( barForward );
			case "SplineSystem.Floor.Facing_Swing": return barFloor is not null && Across( barFloor );
			case "SplineSystem.Floor.Facing_Monkey": return barFloor is not null && !Across( barFloor );
			case "SplineSystem.Forward.Type_NoSpline": return barForward is null;
			case "SplineSystem.Floor.Type_NoSpline": return barFloor is null;
			case "SplineSystem.Forward.Type_Bar": return IsBar( barForward );
			case "SplineSystem.Floor.Type_Bar": return IsBar( barFloor );
			case "PairMovementSystem.Spline.Type": return OfType( barForward, GameSplineType.Zipline );
			case "PairMovementSystem.Spline.Type@76710800": return IsBar( barForward );   // the second of that name: the line ahead is a bar
			case "PairMovementSystem.Spline.BarType" or "SplineSystem.Forward.ExtendedType_Balance": return OfType( barForward, GameSplineType.Balance );
			case "SplineSystem.Floor.ExtendedType_Hang": return OfType( barFloor, GameSplineType.Swing );
			case "SplineSystem.Active.ExtendedType_HangAndBalance" or "PairMovementSystem.ActiveSpline.BarType1": return barLine?.Spline is { } s && s.SplineType == GameSplineType.BalanceAndSwing;
			case "SplineAboveBool": return (barForward ?? barFloor) is { } above && above.Point.z - barPlace.z >= 0.001f * Metre;
			case "Character.IsRunning": return barVelocity.WithZ( 0 ).Length > 4;
			case "Character.IsMoving": return barVelocity.WithZ( 0 ).Length > 0.1f;
			case "Character.LookYawLeft": return look > 45 && look < 135;
			case "Character.LookYawRight": return look < -45 && look > -135;
			case "Input.Jump": return JumpPressed;
			case "Input.JumpHold": return held.Jump;
			case "Input.CrouchHold": return held.Duck;
			case "Input.CrouchEnter": return DuckPressed;
			case "Input.Moving": return move.WithZ( 0 ).Length > 0.01f;
			case "Input.LeftStickForward": return move.x > 0.5f;
			case "Input.LeftStickBack": return move.x < -0.5f;
			case "Input.LeftStickLeft": return move.y > 0.5f;
			case "Input.LeftStickRight": return move.y < -0.5f;
			case "Input.ForwardOrBack": return MathF.Abs( move.x ) > 0.5f;
			case "Input.Turn180Hold": return held.Turn;
			case "Input.Turn180" or "Input.Turn180Buffered": return TurnPressed;
			case "SplineSystem.Active.CannotMoveDir_Forward": return barCannot == "Forward";
			case "SplineSystem.Active.CannotMoveDir_Backward": return barCannot == "Backward";
			case "SplineSystem.Active.CannotMoveDir_Left": return barCannot == "Left";
			case "SplineSystem.Active.CannotMoveDir_Right": return barCannot == "Right";
			case "BalanceWalkFailLeft": return barWobble < -0.99f;
			case "BalanceWalkFailRight": return barWobble > 0.99f;
			case "MovementSystem.HasFloor": return FloorBelow( barPlace ) <= 0.32f;
		}
		if ( barUnknown.Add( name ) ) Log.Warning( $"Faith: the bars ask for {name}, which is not known: off" );
		return false;
	}
	static readonly HashSet<string> barUnknown = new();

	/// <summary>A number the flow's tables pick by.</summary>
	float BarNumber( string name ) => name switch
	{
		"SplineSystem.Forward.CameraToClosestPoint.Distance" or "DistanceAbove" => barForward is { } f ? (EyeHeight() - f.Point.z) / Metre : 0,
		"SplineSystem.Forward.DistanceXZ" or "DistanceXZ" => barForward is { } f ? (f.Point - barPlace).WithZ( 0 ).Length / Metre : 0,
		"MovementSystem.CurrentMove" or "CurrentMove" => currentMove,
		"Character.MovingSpeedXZ" or "MovingSpeedXZ" => barVelocity.WithZ( 0 ).Length,
		"SplineSystem.Floor.SplineBehind" or "SplineBehind" => barFloor is { } b && Vector3.Dot( b.Point - barPlace, Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward ) <= 0 ? 1 : 0,
		"Input.Back" => held.Move.x < -0.5f ? 1 : 0,
		_ => barUnknown.Add( name ) ? Unknown( name ) : 0,
	};
	static float Unknown( string name ) { Log.Warning( $"Faith: the bars' tables ask for {name}, which is not known: 0" ); return 0; }
	float EyeHeight() => WorldPosition.z + (model is not null && camera >= 0 ? model[camera].Position.z : 1.6f * Metre);

	/// <summary>
	/// BalanceWalk.EnterIsAllowed: the beam within 1 m, not lower than 0.1 m under her feet, she not rising, and going towards it (or within 0.3 m).
	/// </summary>
	bool BeamAllowed( Vector3 here, Vector3 v )
	{
		if ( barFloor is not { } f ) return false; var to = f.Point - here; var flat = to.WithZ( 0 ); var dir = flat.Length > 0.001f * Metre ? flat.Normal : Vector3.Zero;
		return (Vector3.Dot( v.WithZ( 0 ), dir ) >= -0.1f || to.Length <= 0.3f * Metre) && to.z >= -0.1f * Metre && to.Length <= Metre && v.z <= 0.1f && f.Type is GameSplineType.Balance or GameSplineType.BalanceAndSwing;
	}

	/// <summary>
	/// Into the Bar Stateflow Node (ENTRY: no zip line ahead) from another, by the way that asks for a bar ahead and above or for a beam at her feet:
	/// where the IntoBar Conduit Node lets her in. `forward` / `floor`: that way is open now; `floorAllowed`: it asks for
	/// BalanceWalk.EnterIsAllowed; `hangs`: not for a bar she can only stand on; `neither`: it asks for nothing (the wall-run's).
	/// </summary>
	Vector3? IntoBar( Vector3 here, Vector3 v, float dt, string from, bool forward, bool floor, bool floorAllowed = true, bool hanging = false, bool hangs = false, bool neither = false )
	{
		if ( !forward && !floor && !neither || FaithPoses.Bars is not { } flow ) return null;
		BarSeek( here, hanging ); if ( barForward is null && barFloor is null || OfType( barForward, GameSplineType.Zipline ) ) return null;
		if ( !(neither || forward && IsBar( barForward ) && !(hangs && OfType( barForward, GameSplineType.Balance )) || floor && IsBar( barFloor ) && (!floorAllowed || BeamAllowed( here, v ))) ) return null;
		barPlace = here; barVelocity = v; barCannot = null; float yaw = BodyYaw();
		if ( FaithFlow.Enter( flow.Start, BarState ) is not { } to ) return null;
		if ( rail != Rails.None ) EndRail();
		hang = Hangs.None; hangSeq = null; hangSwitching = false; vault = null; wall = null; wallSeq = null; wallLow = false; wallMove = WallMoves.None; arc = null; meant = null; airSeq = null; falls = false; landPrepare = 0;
		prepareTick = 0; preparePhase = 0; prepareTicksToLand = 0; springboarding = false; coiled = false; coilArc = null; around = null; seq = null; seqSteers = false; ducks = Ducks.None; slideToCrouchTick = -1; dashing = Dashes.None; airborne = true; deathFall = 0;
		barYaw = yaw; barLine = null; barDriver = null; barSet = null; barArc = null; barWobble = 0; node = -1; ResetMoves(); Controller.PreventGrounding( 0.2f );   // the node's Query.ResetMoves
		BarGo( to, null, 10 ); shows = Shows.Bar; barNote = $"{to.Name} from {from}";
		return BarStep( here, dt );
	}

	/// <summary>Into a node of the flow by a way (null: from outside); its blend is the data's (FaithBlends), else `ticks`.</summary>
	void BarGo( FaithFlow.Node to, FaithFlow.Way way, int ticks )
	{
		// where in the next sequence it enters: at the in-window, or as far into it as she is in the same window of this one (BranchInPhase 3)
		float inPhase = 0; if ( way?.InPhase == 3 && barSeq?.Branches.FirstOrDefault( w => w.What == way.Window && barTick >= w.From && barTick <= w.To ) is { } outWindow && outWindow.To > outWindow.From ) inPhase = (barTick - outWindow.From) / (outWindow.To - outWindow.From);
		bool again = ReferenceEquals( to, bar ); if ( !again ) Change( ticks );
		bar = to; barNodeTicks = 0; barFirst = true; barArc = null; if ( !again ) barDriver = null;
		BarPlay( to.Play ); barTick = barCycle = 0;
		if ( way?.InWindow is { } name && barSeq?.BranchIns.FirstOrDefault( w => w.What == name ) is { } into ) { barTick = into.From + (into.To - into.From) * inPhase; barCycle = barTick / MathF.Max( 1, barSeq.Ticks ); }
		if ( FaithPoses.GameNode( to.Name ) is { } tags ) foreach ( var set in tags.IntSets ) if ( set.State == "MovementSystem.CurrentMove" ) currentMove = set.Value;
		barNote = $"{to.Name} {barSeq?.Name} at {barTick:0}";
	}

	void BarPlay( FaithFlow.Play play )
	{
		barSeq = null; barSpace = null; barLayers = Array.Empty<FaithFlow.Play>(); barLoops = play.Loops; barX = barY = barLeanX = barLeanY = float.NaN;
		if ( play.Kind == FaithFlow.Plays.Layers && play.Layers.Length > 0 ) { barLayers = play.Layers[1..]; play = play.Layers[0]; barLoops = play.Loops; }
		if ( play.Kind == FaithFlow.Plays.Sequence ) barSeq = FaithPoses.Sequence( play.Name );
		else if ( play.Kind == FaithFlow.Plays.Table && FaithPoses.Table( play.Name )?.PickGame( BarNumber ) is { } row ) barSeq = FaithPoses.Sequence( FaithPoses.Choose( row, barVelocity.WithZ( 0 ).Length ) );
		else if ( play.Kind == FaithFlow.Plays.Space ) { barSpace = FaithPoses.Space( play.Name ); barSeq = FaithPoses.Sequence( barSpace?.Master ) ?? barSpace?.Sequence.Select( FaithPoses.Sequence ).LastOrDefault( s => s is not null ); }
	}

	/// <summary>A space's items at the signals: their weights, and each as a sequence or a clip with the ticks of one cycle.</summary>
	static List<(FaithSequence Seq, FaithPoses.Clip Clip, float W, float Ticks, int Cycles)> BarItems( FaithBlendSpace s, float x, float y )
	{
		var all = new List<(FaithSequence, FaithPoses.Clip, float, float, int)>(); var w = s.Weights( x, y );
		for ( int i = 0; i < w.Length; i++ )
		{
			if ( w[i] <= 1e-4f ) continue; var q = FaithPoses.Sequence( s.Sequence[i] ); var c = q is null && s.Clip[i] is { } n ? FaithPoses.Get( n ) : null;
			if ( q is not null || c is not null ) all.Add( (q, c, w[i], q?.Ticks ?? c.Length * 60, Math.Max( 1, s.Cycles[i] )) );
		}
		return all;
	}

	/// <summary>The spaces' two signals, each limited a tick as its space says; the first update takes them as they are.</summary>
	(float X, float Y) BarSignals( string space ) => space switch
	{
		"MonkeyClimbBlendSpace" => (held.Move.x, 0),
		"BalanceWalkBlendSpace" => (held.Move.x, BarLean),
		"BalanceWalkLeanBlendSpace" => (BarLean, held.Move.x),
		"BalanceTurnedBlendSpace" => (-held.Move.y, 0),   // stick to the right; the wobble is written 0 in BalanceTurned (kernel c73b0800)
		_ => (0, 0),
	};
	/// <summary>BalanceWalk.AnimationCoefficient: the wobble as its spaces take it.</summary>
	float BarLean => -4 * MathF.Sign( barWobble ) * MathF.Pow( MathF.Abs( barWobble ), 0.75f );
	static void Limit( ref float x, ref float y, (float X, float Y) want, FaithBlendSpace s, float ticks )
	{
		float wx = Math.Clamp( want.X, s.XMin, s.XMax ), wy = Math.Clamp( want.Y, s.YMin, s.YMax );
		x = float.IsNaN( x ) ? wx : x + Math.Clamp( wx - x, -s.XDec * ticks, s.XInc * ticks ); y = float.IsNaN( y ) ? wy : y + Math.Clamp( wy - y, -s.YDec * ticks, s.YInc * ticks );
	}

	/// <summary>
	/// The wobble on a beam (kernel 8c7c0800): the stick to a side pushes it, clamped, and it falls back by itself, slower the faster she goes;
	/// past 0.99 she fails to that side (the recovery, then on). Outside the BalanceWalk node it goes back at 0.5 a second.
	/// </summary>
	void BarWobbles( float dt )
	{
		if ( bar.Name != "BalanceWalk Node" ) { barWobble -= Math.Clamp( barWobble, -0.5f * dt, 0.5f * dt ); return; }
		var stick = Rotation.FromYaw( Controller.EyeAngles.yaw ) * held.Move.WithZ( 0 ); float side = Vector3.Dot( Rotation.FromYaw( barYaw ).Right, stick.Length > 1 ? stick.Normal : stick );
		barWobble += Math.Clamp( side * 5, -1.5f, 1.5f ) * dt;
		float speed = velocity.WithZ( 0 ).Length, back = Math.Clamp( MathF.Abs( barWobble ) / 0.2f, 0, 1 ) * (0.3f - 0.1f * Math.Clamp( (speed - 0.1f) / 2.9f, 0, 1 )) * dt;
		barWobble = Math.Clamp( barWobble - Math.Clamp( barWobble, -back, back ), -1, 1 );
	}

	/// <summary>Her trajectory's place and facing in a sequence at a tick (its own space, metres).</summary>
	static (Vector3 At, float Facing) BarPath( FaithSequence q, float tick )
	{
		if ( q?.Path is not { Length: > 1 } p ) return default; float f = Math.Clamp( tick, 0, p.Length - 1 ); int i = Math.Min( (int)f, p.Length - 2 ); float u = f - i; var a = p[i]; var b = p[i + 1];
		return (Vector3.Lerp( new Vector3( a.X, a.Y, a.Z ), new Vector3( b.X, b.Y, b.Z ), u ), a.Facing + Wrap( b.Facing - a.Facing ) * u);
	}
	static (Vector3 Move, float Turn) BarMoved( FaithSequence q, float from, float to )
	{
		if ( q is null ) return default; if ( to < from ) { var end = BarMoved( q, from, q.Ticks ); var start = BarMoved( q, 0, to ); return (end.Move + start.Move, end.Turn + start.Turn); }
		var a = BarPath( q, from ); var b = BarPath( q, to ); return (Rotation.FromYaw( -a.Facing ) * (b.At - a.At), Wrap( b.Facing - a.Facing ));
	}
	static Vector3 BarMoved( FaithPoses.Clip c, float from, float to )
	{
		if ( c?.Way is not { Length: > 1 } way ) return default; if ( to < from ) return BarMoved( c, from, 1 ) + BarMoved( c, 0, to );
		Vector3 At( float u ) { float f = Math.Clamp( u, 0, 1 ) * (way.Length - 1); int i = Math.Min( (int)f, way.Length - 2 ); return Vector3.Lerp( way[i], way[i + 1], f - i ).WithZ( c.RiseAt( u * c.Length ) ); }
		return At( to ) - At( from );
	}

	/// <summary>The clocks of what plays, on by a step, and her trajectory's own motion over it (metres and degrees, in her frame at its start).</summary>
	(Vector3 Move, float Turn) BarAdvance( float ticks )
	{
		barNodeTicks += ticks; Vector3 move = default; float turn = 0;
		if ( barSpace is not null )
		{
			Limit( ref barX, ref barY, BarSignals( barSpace.Name ), barSpace, ticks ); var items = BarItems( barSpace, barX, barY ); float length = 0, sum = 0;
			foreach ( var i in items ) { length += i.W * i.Ticks / i.Cycles; sum += i.W; }
			float before = barCycle; barCycle += sum > 0 && length > 0 ? ticks * sum / length : 0; barTick = barCycle % 1 * (barSeq?.Ticks ?? 1);
			foreach ( var i in items )
			{
				float a = before % i.Cycles / i.Cycles, b = barCycle % i.Cycles / i.Cycles;
				if ( i.Seq is not null ) { var m = BarMoved( i.Seq, a * i.Seq.Ticks, b * i.Seq.Ticks ); move += m.Move * i.W; turn += m.Turn * i.W; } else move += BarMoved( i.Clip, a, b ) * i.W;
			}
		}
		else if ( barSeq is not null )
		{
			float before = barTick; barTick += ticks; if ( barLoops && barTick >= barSeq.Ticks ) barTick %= MathF.Max( 1, barSeq.Ticks ); else barTick = MathF.Min( barTick, barSeq.Ticks );
			(move, turn) = BarMoved( barSeq, before, barTick );
		}
		// a whole layer over it (BalanceTurnedLayer's second one, no mask) takes her trajectory as well
		foreach ( var l in barLayers )
		{
			if ( l.Additive || FaithPoses.Space( l.Name ) is not { } s ) continue; Limit( ref barLeanX, ref barLeanY, BarSignals( l.Name ), s, ticks ); if ( l.Mask is not null ) continue;
			float t0 = (barNodeTicks - ticks) / 60, t1 = barNodeTicks / 60; move = default; turn = 0; foreach ( var i in BarItems( s, barLeanX, barLeanY ) ) if ( i.Clip is { Length: > 0 } c ) move += BarMoved( c, t0 / c.Length % 1, t1 / c.Length % 1 ) * i.W;
		}
		return (move, turn);
	}

	/// <summary>Where the Connect joint is in her model in what plays now.</summary>
	Transform BarConnect()
	{
		if ( barSpace is null ) return ConnectModelT( barSeq, barTick );
		var items = new List<(FaithPoses.Clip, float, float)>();
		foreach ( var i in BarItems( barSpace, barX, barY ) )
		{
			float u = barCycle % i.Cycles / i.Cycles; if ( i.Clip is { } c ) { items.Add( (c, u * c.Length, i.W) ); continue; }
			float tick = u * i.Seq.Ticks; if ( (i.Seq.Cuts.LastOrDefault( k => tick * 0.5f >= k.At ) ?? i.Seq.Cuts.FirstOrDefault()) is { } cut && FaithPoses.Get( cut.Clip ) is { } clip ) items.Add( (clip, SequenceFrame( cut, tick ) / clip.Rate, i.W) );
		}
		return items.Count > 0 ? ClipsConnect( items.ToArray() ) : global::Transform.Zero;
	}
	/// <summary>Connect's turn when she faces as its driver has her: across the bar as she hangs still on it, along it as she hangs still under it (as RailRest).</summary>
	Rotation BarRest( int alignMode ) => ConnectModelT( FaithPoses.Sequence( alignMode == 2 ? "SwingIdleSeq" : "MonkeyIdleSeq" ), 0 ).Rotation;

	/// <summary>The driver's axis: 0 along the line, 1 its normal, 2 across it, to the side she faced as it started.</summary>
	float BarAxisYaw( FaithRailDriver.Setting s )
	{
		var axis = s.AlignMode switch { 0 => barLine.Tangent, 1 => barLine.Normal, _ => Vector3.Cross( barLine.Tangent, barLine.Normal ) }; axis = axis.WithZ( 0 ); if ( barFlip ) axis = -axis;
		return axis.Length > 1e-4f ? YawOf( axis.Normal ) : barYaw;
	}
	float BarNearest( Vector3 p ) { var ab = barLine.B - barLine.A; return Vector3.Dot( p - barLine.A, ab ) / ab.LengthSquared; }

	/// <summary>A driver's start (0x142f1f590): its line, the point on it nearest its joint (or her), its reach between the ends, its axis' side.</summary>
	bool BarDriverStart( FaithRailDriver.Setting s, Transform connect )
	{
		if ( s.Into && !s.Keep && (s.Floor ? barFloor : barForward) is { } f ) barLine = f.Line; if ( barLine is null ) return false;
		var body = Rotation.FromYaw( barYaw ); barJoint0 = s.AlignJoint ? barPlace + body * Blended( connect.Position ) : barPlace; barTurn0 = body * connect.Rotation; barYaw0 = barYaw;
		barFlip = false; barFlip = Vector3.Dot( Rotation.FromYaw( BarAxisYaw( s ) ).Forward, body.Forward ) < 0;
		float len = MathF.Max( 1e-3f, barLine.Length / Metre ); barMin = s.StartOffset / len; barMax = MathF.Max( barMin, 1 - s.EndOffset / len ); barT = Math.Clamp( BarNearest( barJoint0 ), barMin, barMax );
		return true;
	}

	/// <summary>Places her by the driver on at the tick (the sequence's, else the node's), or by the clip's own motion; the way she is to be swept, if it collides.</summary>
	bool BarDrive( Vector3 move, float turn, float dt )
	{
		bool On( FaithSequence.Window w ) => barTick >= w.From && barTick <= w.To; var tags = FaithPoses.GameNode( bar.Name );
		var falling = barSeq?.Drivers.FirstOrDefault( w => On( w ) && w.What.StartsWith( "FallingDriverAsset:" ) );
		if ( falling is not null && FaithDrivers.Falls.GetValueOrDefault( falling.What["FallingDriverAsset:".Length..].Split( '|', '@' )[0] ) is { } jump )
		{
			barArc ??= FaithArc.Begin( jump, F( barPlace / Metre ), F( velocity.WithZ( 0 ) ), F( Rotation.FromYaw( barYaw ).Forward ), FaithDrivers.Gravity );
			barArc.Time += dt; barPlace = S( barArc.At( barArc.Time ) ) * Metre; barDriver = null; return false;
		}
		FaithSequence.Window Spline( FaithSequence q ) => q?.Drivers.Where( w => (ReferenceEquals( q, tags ) || On( w )) && FaithRailDriver.Get( w.What ) is not null ).OrderByDescending( w => FaithRailDriver.Get( w.What ).Into ).FirstOrDefault();
		var driver = Spline( barSeq ) ?? Spline( tags ); var s = driver is null ? null : FaithRailDriver.Get( driver.What ); var body = Rotation.FromYaw( barYaw );
		if ( s is not null )
		{
			var connect = s.AlignJoint ? BarConnect() : global::Transform.Zero;
			if ( barDriver is null || barDriver.What != driver.What || barDriver.From != driver.From ) { if ( !BarDriverStart( s, connect ) ) s = null; else { barDriver = driver; barSet = s; } }
			if ( s is not null )
			{
				float len = MathF.Max( 1e-3f, barLine.Length / Metre ), axis = BarAxisYaw( s ), was = barT; var extra = Vector3.Zero;
				if ( s.Into )
				{
					float w = driver.To > driver.From ? Math.Clamp( (barTick - driver.From) / (driver.To - driver.From), 0, 1 ) : 1;
					// IntoBalance.InputForwardSpeed: 3 m/s by the stick, along the line as she faces it
					if ( s.Speed is not null ) barT = Math.Clamp( barT + (Vector3.Dot( barLine.Tangent, body.Forward ) >= 0 ? 3 : -3) * held.Move.x * dt / len, barMin, barMax );
					var target = barLine.At( barT );
					// SmoothAlign: a cubic curve that leaves along the way she came with and comes to rest on the line (its second point 3 ticks of it on: INFERRED)
					var at = s.SmoothAlign ? Curve( barJoint0, barJoint0 + barVelocity * Metre * 0.05f, target, target, w ) : Vector3.Lerp( barJoint0, target, w );
					if ( !s.AlignJoint ) { barPlace = at; barYaw = barYaw0 + Wrap( axis - barYaw0 ) * w; return false; }
					barYaw = (Rotation.Slerp( barTurn0, Rotation.FromYaw( axis ) * BarRest( s.AlignMode ), w ) * connect.Rotation.Inverse).Angles().yaw; barPlace = at - Rotation.FromYaw( barYaw ) * Blended( connect.Position );
					return false;
				}
				float t = BarNearest( barLine.At( barT ) + body * move * Metre ); barT = Math.Clamp( t, barMin, barMax );
				if ( !s.Clamp && t != barT ) extra = (barLine.B - barLine.A) * (t - barT);   // without ClampPosition the step's own motion goes on past the end
				// which way she cannot go on from here (0x142f17290)
				bool atEnd = barT >= barMax - 1.5e-5f, atStart = barT <= barMin + 1.5e-5f; if ( barFlip ) (atEnd, atStart) = (atStart, atEnd);
				barCannot = s.AlignMode == 2 ? atEnd ? "Left" : atStart ? "Right" : null : atEnd ? "Forward" : atStart ? "Backward" : null;
				if ( s.AlignJoint )
				{
					barYaw = s.AlignRotation ? (Rotation.FromYaw( axis ) * BarRest( s.AlignMode ) * connect.Rotation.Inverse).Angles().yaw : barYaw + turn;
					barPlace = barLine.At( barT ) + extra - Rotation.FromYaw( barYaw ) * Blended( connect.Position );
				}
				else { barYaw = s.AlignRotation ? axis : barYaw + turn; barPlace = barLine.At( barT ) + extra; }
				return s.Collision;
			}
		}
		barDriver = null; barPlace += body * move * Metre; barYaw += turn; return false;
	}
	static Vector3 Curve( Vector3 a, Vector3 b, Vector3 c, Vector3 d, float u ) { float r = 1 - u; return a * (r * r * r) + b * (3 * r * r * u) + c * (3 * r * u * u) + d * (u * u * u); }

	/// <summary>
	/// Her look follows what turns her by the steering mode (0x142f2c410 and 0x142f2b4f0, read again 2026-12-24): what her driver turns her beyond
	/// the animation's own turn (feature +0xdfc) in modes 0, 2, 3 and 4; the animation's turn itself in modes 3 and 4 alone. So in a turn to the
	/// side on a bar (mode 2, the Bar Stateflow Node's) the look stays where it was, and in a turn about it goes round with her (3).
	/// </summary>
	void BarLook( float was, float turn )
	{
		int mode = barSeq?.SteeringAt( barTick ) is int q && q >= 0 ? q : FaithPoses.GameNode( bar?.Name )?.Steering.LastOrDefault( w => barNodeTicks >= w.From || w.From <= 0 ) is { } n && int.TryParse( n.What, out int m ) ? m : 2;
		if ( mode == 1 ) return; float all = Wrap( barYaw - was ), own = mode is 3 or 4 ? 0 : turn; LookFollows( 0, Wrap( all - own ) );
	}

	/// <summary>A step on a bar: the clocks, the driver, then the ways out - the flow's own, then the Bar Stateflow Node's.</summary>
	Vector3 BarStep( Vector3 here, float dt )
	{
		if ( barLine is { Spline: var gone } && !gone.IsValid() ) { EndBar(); return FallFrom( here, velocity, dt ); }   // Bar.LostSpline
		float ticks = dt * 60, before = barFirst ? barTick - 1e-3f : barTick, beforeCycle = barCycle; bool first = barFirst; barFirst = false;
		var (move, turn) = BarAdvance( ticks ); BarWobbles( dt ); float was = barYaw; var from = barPlace; bool swept = BarDrive( move, turn, dt ); BarLook( was, turn );
		if ( swept )
		{
			// OnBarDriver collides: what stands on the beam stops her (swept a step's height over it, so that the beam itself does not)
			var up = Vector3.Up * 0.15f * Metre; var hit = Sweep( from + up, barPlace + up ).Run();
			if ( hit.Hit && !hit.StartedSolid && MathF.Abs( hit.Normal.z ) < 0.5f ) { barPlace = from + (barPlace - from) * MathF.Max( 0, hit.Fraction - 0.01f ); barT = Math.Clamp( BarNearest( barPlace ), barMin, barMax ); }
		}
		velocity = (barPlace - from) / Metre / dt; barVelocity = velocity; Controller.PreventGrounding( 0.2f ); BarQueries();
		// a window is open if any of it lies in the step; a loop's step over its end counts to the end and from the start
		bool wrapped = barTick < before && !first; bool Open( string name ) => barSeq?.Branches.Any( w => w.What == name && (wrapped ? w.To > before || w.From <= barTick : w.To > before && w.From <= barTick) ) == true;
		bool Ended( int offset ) => barSeq is null || (barLoops ? wrapped : barTick >= barSeq.Ticks - offset);
		if ( FaithFlow.Next( bar, BarState, Open, Ended, first ) is { } next ) { WorldPosition = barPlace; BarGo( next.To, next.Way, 10 ); return Vector3.Zero; }
		if ( Open( "BarRelease" ) && DuckPressed ) { var v = velocity; EndBar(); WorldPosition = barPlace; return FallFrom( barPlace, v, dt ); }
		if ( Open( "JumpOutBar" ) && barCannot is "Forward" or "Backward" && BarState( "MovementSystem.HasFloor" ) )
		{
			var v = velocity.WithZ( 0 ); EndBar(); airborne = false; seq = null; shows = Shows.Stand; Change( 15 ); velocity = v; WorldPosition = barPlace; barNote = "off its end"; return v * Metre;
		}
		// SwingBackBool is off while she swings
		if ( (Open( "JumpOutSwing" ) && held.Jump && held.Move.WithZ( 0 ).Length > 0.01f || Open( "JumpOutBar" ) && JumpPressed) && BarJump( dt ) is { } off ) return off;
		WorldPosition = barPlace; return Vector3.Zero;
	}

	/// <summary>
	/// The JumpFromSplineOrHang node from a bar: MovementSystem.JumpFromSplineDatabase by the move (swing 13, across a beam 14, along it 12); the
	/// sequence's own driver throws her: off a swing the way her trajectory faces (6 m/s, 1.75 m up; a PamCustomArc near the bar may set both), off
	/// a beam by the stick (BalanceWalk.JumpingSpeed 5 m/s ahead, 3 towards a line across; BarTurnedJumpDriverJumpForwardspeedFloat 5.96).
	/// </summary>
	Vector3? BarJump( float dt )
	{
		string pick = FaithPoses.Table( "MovementSystem.JumpFromSplineDatabase" )?.PickGame( n => n is "MovementSystem.CurrentMove" or "Input.Back" ? BarNumber( n ) : 0 );
		if ( FaithPoses.Sequence( pick ) is not { } q || q.Drivers.FirstOrDefault( w => w.What.StartsWith( "FallingDriverAsset:" ) ) is not { } w || FaithDrivers.Falls.GetValueOrDefault( w.What["FallingDriverAsset:".Length..].Split( '|', '@' )[0] ) is not { } s )
		{ barNote = $"no jump off ({pick ?? "none"})"; return null; }
		var facing = Rotation.FromYaw( barYaw ).Forward; var v = velocity; bool swings = s.Name == "SwingJumpDriver"; float height = s.JumpHeight, speed = s.ForwardSpeed;
		if ( s.Name == "BarJumpDriver" ) speed = MathF.Max( held.Move.x * (Across( barFloor ) ? 3 : 5), 0 ); else if ( s.Name == "BarTurnedJumpDriver" ) speed = held.Move.x * 5.96f;
		if ( swings && CatalystArcs.Find( 1, barPlace + Rotation.FromYaw( barYaw ) * BarConnect().Position, facing ) is { } volume ) { height = volume.JumpHeight; speed = volume.ForwardSpeed; }
		var set = new FaithFallSetting
		{
			Name = s.Name, JumpHeight = height, ForwardSpeed = speed, MaxFallingSpeed = s.MaxFallingSpeed, AirControlSpeed = s.AirControlSpeed, AirControlMaximumAngle = s.AirControlMaximumAngle,
			UseLookDirAngleLimit = s.UseLookDirAngleLimit, AssistDistance = s.AssistDistance, AssistPenalty = s.AssistPenalty, GravityY = s.GravityY,
		};
		var here = barPlace; EndBar(); WorldPosition = here;
		var ahead = Rotation.FromYaw( Controller.EyeAngles.yaw ).Forward;
		airborne = true; arc = FaithArc.Begin( set, F( here / Metre ), F( swings ? facing : v.WithZ( 0 ) ), F( swings ? facing : ahead ), FaithDrivers.Gravity ); meant = null;
		jumpStart = here; jumpStartZ = here.z; hasJumped = true; rollTaps = 0; seq = null; falls = false; airTick = 0; fallX = 0;
		airSeq = q; Change( 15 ); shows = Shows.Air; node = -1; barNote = $"{q.Name} {speed:0.0} m/s {height:0.00} m";
		Controller.PreventGrounding( 0.2f ); arc.Time += dt; var to = S( arc.At( arc.Time ) ) * Metre; meant = to; return (to - here) / dt;
	}

	void EndBar()
	{
		LayerLeftBar( barPlace );
		barLeft = barLine; barLeftTicks = 50; bar = null; barLine = null; barSeq = null; barSpace = null; barLayers = Array.Empty<FaithFlow.Play>(); barDriver = null; barSet = null; barArc = null; currentMove = 0;
		if ( shows == Shows.Bar ) shows = Shows.Air;
	}

	/// <summary>The jump-off sequences the JumpFromSplineOrHang node plays: from a ledge, a pipe or a ladder, a beam, a swing.</summary>
	static bool JumpsOff( FaithSequence q ) => q is not null && (q.Name.EndsWith( "JumpOffSeq" ) || q.Name.StartsWith( "SwingJumpOut" ));

	/// <summary>What plays on the bar now, for its marks: a space's master, but standing still the item shown (its master is the walk).</summary>
	(FaithSequence, float) BarPlaying() => barSpace is not null && MathF.Abs( barX ) < 0.1f && BarItems( barSpace, barX, barY ).OrderByDescending( i => i.W ).FirstOrDefault().Seq is { } still ? (still, barCycle % 1 * still.Ticks) : (barSeq, barTick);

	/// <summary>The camera's limits on a bar: the sequence's, else the node's, else the Bar Stateflow Node's.</summary>
	FaithSequence.Limit BarLimit() { var n = FaithPoses.GameNode( bar?.Name ); return barSeq?.LimitAt( barTick ) ?? n?.LimitAt( barNodeTicks ) ?? n?.LimitAt( 0 ) ?? FaithPoses.GameNode( FaithPoses.BarNode )?.LimitAt( 0 ); }

	/// <summary>A space's signals for the pose: as the last update limited them; before the node's first update, as that will take them.</summary>
	(float X, float Y) ShownSignals( FaithBlendSpace s, float x, float y ) { if ( float.IsNaN( x ) || float.IsNaN( y ) ) Limit( ref x, ref y, BarSignals( s.Name ), s, 0 ); return (x, y); }

	FaithPoseSum barLayer;
	/// <summary>Her pose on a bar: the sequence or the blend space, then a layer set's others over it as their masks and blend modes say.</summary>
	void BarPose()
	{
		if ( bar is null ) return; float ahead = Shown( 0 );
		if ( barSpace is null ) AddSequence( barSeq, barLoops ? barTick + ahead : MathF.Min( barTick + ahead, barSeq?.Ticks ?? 0 ), 1, loopLast: barLoops );
		else { var (x, y) = ShownSignals( barSpace, barX, barY ); AddItems( BarItems( barSpace, x, y ), i => ((barCycle + ahead / MathF.Max( 1, barSeq?.Ticks ?? 60 )) % i.Cycles) / i.Cycles ); }
		if ( barLayers.Length == 0 || target.Weight <= 0 ) return;
		float seconds = (barNodeTicks + ahead) / 60; barLayer ??= new FaithPoseSum( target.Move.Length ); outSeq = null; outW = 0;
		foreach ( var l in barLayers )
		{
			var mask = FaithAdditive.MaskOf( l.Mask ); FaithAdditive.Plain add = null;
			if ( l.Additive ) { if ( FaithAdditive.Delta( l.Name ) is not { } d ) continue; add = new FaithAdditive.Plain { Clip = d, Mask = mask, Weight = 1 }; }
			else
			{
				if ( FaithPoses.Space( l.Name ) is not { } s ) continue; var (x, y) = ShownSignals( s, barLeanX, barLeanY );
				var keep = target; barLayer.Clear(); target = barLayer; AddItems( BarItems( s, x, y ), i => i.Clip is { Length: > 0 } c ? seconds / c.Length % 1 : 0 ); target = keep; if ( barLayer.Weight <= 0 ) continue;
			}
			for ( int b = 0; b < target.Move.Length; b++ )
			{
				var t = target.Local( b );
				if ( add is not null ) t = LayPlain( t, b, add, seconds, 1 );
				else { var o = barLayer.Local( b ); float wr = mask?.Rot[b] ?? 1, wp = mask?.Pos[b] ?? 1; if ( wr <= 0 && wp <= 0 ) continue; t = new Transform( Vector3.Lerp( t.Position, o.Position, wp ), Rotation.Slerp( t.Rotation, o.Rotation, wr ) ); }
				target.Move[b] = t.Position * target.Weight; target.Turn[b] = new System.Numerics.Vector4( t.Rotation.x, t.Rotation.y, t.Rotation.z, t.Rotation.w ) * target.Weight;
			}
		}
	}

	void AddItems( List<(FaithSequence Seq, FaithPoses.Clip Clip, float W, float Ticks, int Cycles)> items, Func<(FaithSequence Seq, FaithPoses.Clip Clip, float W, float Ticks, int Cycles), float> phase )
	{
		bool had = noRecord; noRecord = true;   // not one sequence: its pose stands still under the blend out of it
		foreach ( var i in items ) { float u = phase( i ); if ( i.Seq is not null ) AddSequence( i.Seq, u * i.Seq.Ticks, i.W ); else target.Add( i.Clip, u * i.Clip.Length, true, i.W ); }
		noRecord = had;
	}
}
