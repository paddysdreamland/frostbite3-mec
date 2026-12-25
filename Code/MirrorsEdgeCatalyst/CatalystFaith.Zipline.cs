using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Riding the zip lines, from the game's code and data (traced 2026-12-25; C:/FrostbitePort/reference/faith_map/splines/SPLINE_MAP.md 13):
// - found by the query ahead of her head that finds the bars (CatalystFaith.Bars.cs, FindBar), in the air only, Ctrl not held: out of the Fall and the
//   Springboard node at any time, the Jump and JumpFromSplineOrHang nodes in JumpBranch, the Wallrun node (not the low one) at any time;
// - IntoZipline plays ZiplineStartSeq (90 ticks): the IntoZiplineDriver brings her hands (the Connect joint) onto the line in 16 ticks and turns her
//   along it, the way she faces; then the ZiplineDriver holds them there. Its speed: hers along the line as she takes hold, from then on 1.5 m/s
//   more every second, up to 5 more with the stick ahead and 10 less with it back, always within 11 to 18 m/s, times the line's own factor;
// - always from the line's first point to its last: held the wrong way round she turns about on it (IntoZipLineTurn180, by the side she hangs on);
// - Zipline: ZiplineBlendSpace by the speed, and ZipLineSwing laid over it: how far she swings to the sides comes from how fast she came across it;
// - off it: Ctrl, Space (from tick 50 of the start), a metre before the end, a floor under her, the line's last part where it lets go of her. She
//   falls with the speed she has, there is no jump off a zip line; and where the line does not let her off at its end (ExitAtEnd), or something
//   holds it, she hits the wall (ZiplineIntoWall). JumpThroughGlass, a way out, and the line's AssistSpeed (no reader found) are not built.
// A quirk of the game's, kept: her last step before the end is cut short by the end, and it is the speed of that step she falls off with.
public sealed partial class CatalystFaithMode
{
	enum Zips { None, Into, Ride, Turn, Wall }
	Zips zip; CatalystRails.Line zipLine; FaithSequence zipSeq; FaithSequence.Window zipDriver; FaithArc zipArc;
	/// <summary>Her place (her trajectory) and facing on it; the ticks of the node she is in; whether its first update is still to come.</summary>
	Vector3 zipPlace; float zipYaw, zipTick; bool zipFirst;
	/// <summary>The driver on: where her hands and her facing were as it began, the share of the line they are at, its reach, whether she faces against it.</summary>
	Vector3 zipJoint0; float zipYaw0, zipT, zipMax; bool zipFlip;
	/// <summary>SplineSystem.Active.CannotMoveDir, and LostSpline.</summary>
	string zipCannot; bool zipLost;
	/// <summary>Movement.Zipline.Speed and .PerpendicularSpeed (m/s), Zipline.Swing.CachedDirection (degrees, over 0: she hangs left of the line), Swing.TimeFloat.</summary>
	float zipSpeed, zipAcross, zipSide, zipTime; float zipBlend; string zipNote = "-";

	/// <summary>The state-flow node she is in on a zip line.</summary>
	string ZipNode => zip switch { Zips.Into => "IntoZipline Node", Zips.Turn => "IntoZipLineTurn180 Node", Zips.Wall => "ZiplineIntoWall Node", _ => "Zipline Node" };

	/// <summary>What the query asks of a zip line it found: her body beside it and not past an end, not in its last part (NoAttach), and nothing between.</summary>
	bool ZipReach( Vector3 at, CatalystRails.Hit hit )
	{
		var path = hit.Line.Path; var body = at.WithZ( Math.Clamp( hit.Point.z, at.z, at.z + 1.5f * Metre ) ); var a = path.At( 0 ); var ab = path.At( 1 ) - a;
		float along = Vector3.Dot( body - a, ab ) / ab.LengthSquared; if ( along < 0 || along > 1 ) return false;
		if ( 1 - hit.Line.Spline.ZiplineNoAttachDistance < hit.T + 1.5e-5f ) return false;
		var tr = Scene.Trace.Ray( body, hit.Point ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water", "ladder" ).Run();
		return !tr.Hit || (hit.Point - tr.HitPosition).Length < 0.1f * Metre;   // ours: the cable's own shape round the line is not in the way
	}

	/// <summary>Into the IntoZipline node (ENTRY: a zip line ahead, Ctrl not held, no floor), with a velocity in m/s.</summary>
	Vector3? IntoZip( Vector3 here, Vector3 v, float dt, string from )
	{
		if ( held.Duck || FindBar( here, 0.4f, 1.8f, 0.3f, barLeftTicks > 0 ? barLeft : null ) is not { } f || !OfType( f, GameSplineType.Zipline ) || f.Line.Path is not { } path ) return null;
		if ( Floor() is not null || FaithPoses.Sequence( "ZiplineStartSeq" ) is null ) return null;
		float yaw = BodyYaw(); if ( rail != Rails.None ) EndRail();
		hang = Hangs.None; hangSeq = null; hangSwitching = false; vault = null; wall = null; wallSeq = null; wallLow = false; wallMove = WallMoves.None; arc = null; meant = null; airSeq = null; falls = false; landPrepare = 0;
		prepareTick = 0; preparePhase = 0; prepareTicksToLand = 0; springboarding = false; coiled = false; coilArc = null; around = null; seq = null; seqSteers = false; ducks = Ducks.None; slideToCrouchTick = -1; dashing = Dashes.None; airborne = true; deathFall = 0;
		zipLine = f.Line; zipPlace = here; zipYaw = yaw; zipTime = 0; zipBlend = float.NaN; velocity = v;
		// the driver's start: her velocity along the line, and across it on the level
		float t = path.Nearest( f.Point ).T; var along = path.TangentAt( t ); var flat = along.WithZ( 0 ).Normal; var level = v.WithZ( 0 );
		zipSpeed = Vector3.Dot( v, along ); zipAcross = (level - flat * Vector3.Dot( level, flat )).Length;
		// which side of the line she hangs on (0x142efaff0): her way to it against the line's normal, across the line
		var to = f.Point - here; to -= along * Vector3.Dot( to, along ); var n = path.NormalAt( t ); if ( Vector3.Dot( n, to ) > 0 ) n = -n; to = to.Normal;
		zipSide = -MathF.Sign( Vector3.Dot( Vector3.Cross( along, n ), to ) ) * MathF.Acos( Math.Clamp( MathF.Abs( Vector3.Dot( n, to ) ), 0, 1 ) ) * 180 / MathF.PI;
		runsAny = 10;   // the node's ConsecutiveWallruns.AnyType: no wall-run after a zip line before she has landed
		ZipGo( Zips.Into ); shows = Shows.Zip; node = -1; Controller.PreventGrounding( 0.2f );
		zipNote = $"from {from} at {t:0.00}: {zipSpeed:0.0} m/s along, {zipAcross:0.0} across, side {zipSide:0}";
		return ZipStep( here, dt );
	}

	void ZipGo( Zips to )
	{
		zip = to; zipTick = 0; zipFirst = true; zipDriver = null; zipArc = null; currentMove = 29; rollTaps = 0;
		zipSeq = FaithPoses.Sequence( to switch { Zips.Into => "ZiplineStartSeq", Zips.Wall => "ZiplineIntoWall", Zips.Turn => zipSide < 0 ? "ZiplineStart180LeftSeq" : "ZiplineStart180RightSeq", _ => null } );
		Change( 10 );
	}

	/// <summary>A step on a zip line: the speed, the driver, then the node's ways out in their order.</summary>
	Vector3 ZipStep( Vector3 here, float dt )
	{
		if ( zipLine?.Path is null || !zipLine.Spline.IsValid() || !zipLine.Spline.Enabled ) return ZipOff( here, dt, "the line is gone" );
		float before = zipTick; bool first = zipFirst; zipTick += dt * 60; zipFirst = false; Controller.PreventGrounding( 0.2f );
		bool Open( string name ) => zipSeq?.Branches.Any( w => w.What == name && w.To > before && w.From <= zipTick ) == true;
		bool ended = zipSeq is not null && (Open( "EndBranch" ) || zipTick >= zipSeq.Ticks);
		if ( zip == Zips.Wall ) return ended || zipSeq is null ? ZipOff( here, dt, "off the wall" ) : ZipHits( here, before, dt );
		if ( zip is Zips.Into or Zips.Ride )
		{
			// kernel 76610800, which both nodes run
			zipSpeed = Math.Clamp( zipSpeed + (1.5f + Math.Clamp( held.Move.x * 10, -10, 5 )) * dt, 11, 18 );
			zipAcross = MathF.Max( Math.Clamp( zipAcross, 0, 6 ) - 0.06f * dt, 0 ); zipTime += dt;
			if ( FaithPoses.Line( FaithPoses.ZipLines[0] ) is { } space ) zipBlend = float.IsNaN( zipBlend ) ? zipSpeed : zipBlend + Math.Clamp( zipSpeed - zipBlend, -space.XDec * dt * 60, space.XInc * dt * 60 );
		}
		var from = zipPlace; float was = zipYaw; ZipDrive( before, dt ); LookFollows( was, zipYaw );   // no steering tag: the feature's own mode 3, her look goes round with her
		velocity = (zipPlace - from) / Metre / dt; WorldPosition = zipPlace;
		bool lost = zipLost && !first, floor = zip != Zips.Into && FloorBelow( zipPlace ) <= 0.32f, end = zipCannot == "Forward";
		switch ( zip )
		{
			case Zips.Into:
				if ( held.Duck || JumpPressed && Open( "FallOut" ) || lost ) return ZipOff( zipPlace, dt, held.Duck ? "let go" : lost ? "dropped" : "space" );
				if ( ended ) ZipGo( Zips.Ride );
				else if ( Open( "MoveOut" ) && end ) ZipGo( Zips.Wall );
				// ZipLineBackwardsBool: she does not face the way the line goes
				else if ( Open( "MoveOut" ) && Vector3.Dot( Rotation.FromYaw( zipYaw ).Forward, zipLine.Path.TangentAt( zipT ) ) < 0 ) ZipGo( Zips.Turn );
				break;
			case Zips.Ride:
				if ( held.Duck || JumpPressed || end && zipLine.ExitAtEnd ) return ZipOff( zipPlace, dt, held.Duck ? "let go" : JumpPressed ? "space" : "its end" );
				if ( end ) ZipGo( Zips.Wall );
				else if ( floor || lost ) return ZipOff( zipPlace, dt, floor ? "a floor" : "dropped" );
				break;
			case Zips.Turn:
				if ( held.Duck ) return ZipOff( zipPlace, dt, "let go" );
				if ( ended || zipSeq is null ) ZipGo( Zips.Ride );
				else if ( end ) ZipGo( Zips.Wall );
				else if ( floor ) return ZipOff( zipPlace, dt, "a floor" );
				break;
		}
		return Vector3.Zero;
	}

	/// <summary>
	/// Places her by the driver on at the tick (the sequence's, else the Zipline node's own): Connect, between her hands, onto the line at the share the
	/// speed has brought it to, her trajectory from there. The last one begun counts (the half turn's own under the one it ends in).
	/// </summary>
	void ZipDrive( float before, float dt )
	{
		var path = zipLine.Path; var spline = zipLine.Spline; float len = MathF.Max( 1e-3f, zipLine.Length / Metre );
		// (a sequence's last step can pass its end: its last driver still, not none for that step)
		var q = zipSeq ?? FaithPoses.GameNode( ZipNode ); float now = zipSeq is null ? zipTick : MathF.Min( zipTick, zipSeq.Ticks ); var driver = q?.Drivers.LastOrDefault( w => now >= w.From && now <= w.To && FaithRailDriver.Get( w.What ) is not null );
		if ( driver is null || FaithRailDriver.Get( driver.What ) is not { } s ) { zipNote = $"{ZipNode}: no driver at {zipTick:0}"; return; }
		var connect = ZipConnect(); var body = Rotation.FromYaw( zipYaw );
		// the line's way on the level, against it where she faces that way
		float Axis() { var a = path.TangentAt( zipT ).WithZ( 0 ); return a.Length < 1e-4f ? zipYaw : YawOf( zipFlip ? -a : a ); }
		if ( driver != zipDriver )
		{
			zipDriver = driver; zipJoint0 = zipPlace + body * Blended( connect.Position ); zipYaw0 = zipYaw; zipMax = MathF.Max( 0, 1 - s.EndOffset / len ); zipT = Math.Clamp( path.Nearest( zipJoint0 ).T, 0, zipMax );
			zipFlip = false; zipFlip = Vector3.Dot( Rotation.FromYaw( Axis() ).Forward, body.Forward ) < 0;
		}
		if ( s.Speed is not null ) zipT = Math.Clamp( zipT + spline.SpeedMultiplier * zipSpeed * dt / len, 0, zipMax );
		zipLost = spline.ZiplineForceDetachDistance > 0 && 1 - spline.ZiplineForceDetachDistance < zipT + 1.5e-5f;
		if ( s.Into )
		{
			float w = driver.To > driver.From ? Math.Clamp( (zipTick - driver.From) / (driver.To - driver.From), 0, 1 ) : 1;
			zipYaw = zipYaw0 + Wrap( Axis() - zipYaw0 ) * w; zipCannot = null;
			zipPlace = Vector3.Lerp( zipJoint0, path.At( zipT ), w ) - Rotation.FromYaw( zipYaw ) * Blended( connect.Position ); return;
		}
		// the end is ahead of her, or behind where she faces the other way (0x142f17290)
		zipCannot = zipT + 1.5e-5f >= zipMax ? zipFlip ? "Backward" : "Forward" : zipT <= 1.5e-5f ? zipFlip ? "Forward" : "Backward" : null;
		zipYaw = s.AlignRotation ? Axis() : zipYaw + BarMoved( zipSeq, before, zipTick ).Turn;   // the half turn is the clip's
		zipPlace = path.At( zipT ) - Rotation.FromYaw( zipYaw ) * Blended( connect.Position );
	}

	/// <summary>Against what the line ends at: the clip's own way (a CollisionDriver), then the FallingDriver from tick 40, both stopped by what is there.</summary>
	Vector3 ZipHits( Vector3 here, float before, float dt )
	{
		bool drops = zipSeq.Drivers.Any( w => zipTick >= w.From && zipTick <= w.To && w.What.StartsWith( "FallingDriverAsset:" ) ); Vector3 way;
		if ( drops && FaithDrivers.Falls.GetValueOrDefault( "FallingDriver" ) is { } setting )
		{
			if ( zipArc is null ) { zipArc = FaithArc.Begin( setting, F( here / Metre ), F( velocity ), F( Rotation.FromYaw( zipYaw ).Forward ), FaithDrivers.Gravity ); zipArc.Up = velocity.z; }
			var at = zipArc.At( zipArc.Time ); zipArc.Time += dt; way = S( zipArc.At( zipArc.Time ) - at );
		}
		else { var (move, turn) = BarMoved( zipSeq, before, MathF.Min( zipTick, zipSeq.Ticks ) ); way = Rotation.FromYaw( zipYaw ) * move; float was = zipYaw; zipYaw += turn; LookFollows( was, zipYaw ); }
		velocity = way / dt; zipPlace = here + way * Metre; return velocity * Metre;
	}

	/// <summary>Into the Fall node with the speed she has; it plays MovementSystem.FallDatabase's row for the move she comes from (JumpFallZiplineSeq).</summary>
	Vector3 ZipOff( Vector3 here, float dt, string why )
	{
		var v = velocity; LayerLeftBar( here ); barLeft = zipLine; barLeftTicks = 50;
		zipNote = $"off: {why} at {zipT:0.00}, {v.WithZ( 0 ).Length:0.0} m/s on the level, {v.z:0.0} up";
		var row = FaithPoses.Sequence( FaithPoses.Table( FaithPoses.FallTables[0] )?.PickGame( _ => 29 ) ); WorldPosition = here; rollTaps = 0;
		var go = FallFrom( here, v, dt ); fallSeq = row; currentMove = row?.IntSets.FirstOrDefault( s => s.State == "MovementSystem.CurrentMove" ).Value ?? 0;
		zip = Zips.None; zipLine = null; zipSeq = null; zipDriver = null; zipArc = null; return go;
	}

	/// <summary>What the Zipline node's blend space plays (a loop, its clips side by side by the speed), `ahead` ticks on.</summary>
	(FaithPoses.Clip Clip, float Time, float W)[] ZipItems( float ahead )
	{
		if ( FaithPoses.Line( FaithPoses.ZipLines[0] ) is not { } space ) return Array.Empty<(FaithPoses.Clip, float, float)>();
		var w = space.Weights( float.IsNaN( zipBlend ) ? zipSpeed : zipBlend ); var all = new List<(FaithPoses.Clip, float, float)>();
		for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 1e-4f && FaithPoses.Get( space.Sequence[i] ) is { Length: > 0 } c ) all.Add( (c, (zipTick + ahead) / 60 % c.Length, w[i]) );
		return all.ToArray();
	}
	Transform ZipConnect() => zipSeq is not null ? ConnectModelT( zipSeq, MathF.Min( zipTick, zipSeq.Ticks ) ) : ZipItems( 0 ) is { Length: > 0 } items ? ClipsConnect( items ) : global::Transform.Zero;

	/// <summary>Zipline.SwingFloat, 0 to 1: how far through ZipLineSwing she is, from one side to the other and back.</summary>
	float ZipSwing( float ahead ) => (MathF.Sin( 2 * (zipTime + ahead / 60) ) * (zipSide > 0 ? 1 : -1) * Math.Clamp( 0.5f * zipAcross, 0, 1 ) + 1) / 2;

	/// <summary>Her pose on a zip line: the sequence or the blend space, and in the two nodes with those layers the swing over it.</summary>
	void ZipPose()
	{
		float ahead = Shown( 0 );
		if ( zipSeq is not null ) AddSequence( zipSeq, MathF.Min( zipTick + ahead, zipSeq.Ticks ), 1 );
		else foreach ( var (c, time, w) in ZipItems( ahead ) ) target.Add( c, time, true, w );
		if ( zip is not (Zips.Into or Zips.Ride) || target.Weight <= 0 || FaithAdditive.Delta( FaithPoses.ZipSwing ) is not { Frames: > 1 } d ) return;
		var swing = new FaithAdditive.Plain { Clip = d, Weight = 1 }; float seconds = Math.Clamp( ZipSwing( ahead ), 0, 0.9999f ) * (d.Frames - 1) / d.Rate;
		for ( int b = 0; b < target.Move.Length; b++ )
		{
			var t = LayPlain( target.Local( b ), b, swing, seconds, 1 );
			target.Move[b] = t.Position * target.Weight; target.Turn[b] = new System.Numerics.Vector4( t.Rotation.x, t.Rotation.y, t.Rotation.z, t.Rotation.w ) * target.Weight;
		}
	}
}
