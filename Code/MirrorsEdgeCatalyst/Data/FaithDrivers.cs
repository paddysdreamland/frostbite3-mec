using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

// Inside the namespace on purpose (as MotionClips.cs, see MeshSet.cs): the s&box vectors must not win here.
using System.Numerics;
using Frostbite3.Formats;

// Faith's walking and falling drivers, written after what the game's code does (traced 2026-12-19 from the user's dump; the facts, with
// the functions they come from, are in C:\FrostbitePort\reference\faith_map\FAITH_MAP.md section 5b). Our own code: nothing here is a
// translation of decompiled code, only the rules it showed. Metres, seconds, radians; Y up, as the game's own data.

/// <summary>A Bezier curve of the animation package (BezierPoint lists: SpeedCurve, MaximumSpeedCurve), read as the game reads it.</summary>
public sealed class FaithCurve
{
	readonly Vector2[] p, inT, outT;
	public FaithCurve( Vector2[] points, Vector2[] inTangents, Vector2[] outTangents ) { p = points; inT = inTangents; outT = outTangents; }

	/// <summary>
	/// The curve's value at x (0..1): the segment whose x range holds it, the share along it taken linearly from x, and a cubic Bezier with
	/// P0 = point i, P1 = P0 + its out tangent, P2 = point i+1 + its in tangent, P3 = point i+1; the value is y (0x142f07e70, 0x142b29cf0).
	/// </summary>
	public float At( float x )
	{
		x = Math.Clamp( x, 0, 1 ); const float eps = 1.1920929e-7f;
		for ( int i = 0; i + 1 < p.Length; i++ )
		{
			if ( x < p[i].X - eps || x > p[i + 1].X + eps ) continue;
			float span = p[i + 1].X - p[i].X; float u = span > 0 ? Math.Clamp( (x - p[i].X) / span, 0, 1 ) : 0;
			Vector2 a = p[i], b = p[i] + outT[i], c = p[i + 1] + inT[i + 1], d = p[i + 1];
			Vector2 ab = Vector2.Lerp( a, b, u ), bc = Vector2.Lerp( b, c, u ), cd = Vector2.Lerp( c, d, u );
			return Vector2.Lerp( Vector2.Lerp( ab, bc, u ), Vector2.Lerp( bc, cd, u ), u ).Y;
		}
		return p.Length > 0 ? p[^1].Y : 0;
	}

	/// <summary>Its slope at x: the differences over 0.01 to each side that lies inside 0..1, averaged (0x142f4a170).</summary>
	public float Slope( float x )
	{
		const float h = 0.01f; float f = At( x ), sum = 0; int n = 0;
		if ( x + h <= 1 ) { sum += (At( x + h ) - f) / h; n++; }
		if ( x - h >= 0 ) { sum += (f - At( x - h )) / h; n++; }
		return n == 0 ? 0 : sum / n;
	}

	/// <summary>Where on the curve it has the value y: from 0.5, steps of 0.25 halving, five tries, within 0.01 (0x142f48bc0).</summary>
	public float Inverse( float y )
	{
		float x = 0.5f, step = Slope( 0.5f ) < 0 ? -0.25f : 0.25f;
		for ( int i = 0; i < 5; i++ )
		{
			float v = At( x ); if ( MathF.Abs( v - y ) < 0.01f ) return x;
			x += v - y <= 0 ? step : -step; step *= 0.5f;
		}
		return x;
	}
}

/// <summary>A WalkingSettingAsset (WalkSetting.Walk, WalkSetting.Sprint).</summary>
public sealed class FaithWalkSetting
{
	public string Name;
	public float ForwardFriction, BackwardFriction, StrafeFriction, AboveMaximumSpeedDeceleration, DirectionalChange, TurnDeceleration, MaximumTime, MaximumSpeed;
	public FaithCurve Speed, MaximumSpeedCurve;
}

/// <summary>
/// The Springboard Driver: a falling driver whose take-off (0x142f49500) goes by her entry speed: t = clamp((speed - MinScale) / (MaxScale -
/// MinScale), 0, 1), forward speed lerp(MinForward, MaxForward, t), jump height lerp(MinHeight, MaxHeight, t); Faith's tweak (SpringboardDriverSettings)
/// over the asset's own (MinimumJumpHeight / MinimumForwardSpeed and its base's JumpHeight / ForwardSpeed).
/// </summary>
public sealed class FaithSpringboardSetting { public FaithFallSetting Fall; public float MinForward, MaxForward, MinHeight, MaxHeight, MinScale, MaxScale; }

/// <summary>A FallingDriverAsset, with the character's own tweak of it where her blueprint has one (PamMovementMetricTweakData).</summary>
public sealed class FaithFallSetting
{
	public string Name;
	public float JumpHeight, ForwardSpeed, MaxFallingSpeed, AirControlSpeed, AirControlMaximumAngle;
	/// <summary>UseLookDirAngleLimit (degrees): the take-off goes where she looks when that is within this of her running direction (0x142f49ac0).</summary>
	public float UseLookDirAngleLimit;
	/// <summary>AllowedJumpAssistDistance and JumpAssistPenalty (the driver's, or her blueprint's tweak, 0x142f49350): the jump assist.</summary>
	public float AssistDistance, AssistPenalty = 1;
	/// <summary>
	/// GravityY when the driver binds a game state of its own: JumpCrouchDriver's Character.LowGravity (-5 m/s^2, its FloatAsset's Default; the
	/// crouch jump's dive), JumpSwingAroundCornerDriver's Character.SwingAroundGravityY (-9). Null: Character.GravityY (FaithDrivers.Gravity).
	/// </summary>
	public float? GravityY;
}

/// <summary>
/// The Coil Driver (CoilDriverAsset; asset ctor 0x142efd0d0, runtime 0x142edfd90, update 0x142f085e0, read 2026-12-20): CoilHeight (0.64),
/// CoilBlendInTicks (10; the asset's default 30), MaxFallingSpeed (20).
/// </summary>
public sealed class FaithCoilSetting
{
	public float Height, BlendInTicks, MaxFallingSpeed;
}

/// <summary>
/// The UncontrolledSlideDriver (UncontrolledSlideDriveAsset, update 0x142f105a0, traced 2026-12-24): Gravity (m/s^2, along the slope whatever its
/// angle), MaxSlideSpeed and MaxStrafeSpeed (m/s), InitialSpeedLoss (percent; 0 in the data and not applied here), DetectedExitRayLength
/// (metres). Its RotationSpeed (1080) is not read by the update.
/// </summary>
public sealed class FaithSlipSetting
{
	public float Gravity, MaxSlideSpeed, MaxStrafeSpeed, InitialSpeedLoss, DetectedExitRayLength;
}

public static class FaithDrivers
{
	/// <summary>The uncontrolled slide's driver, and its end's walking driver (UncontrollableSlideEndDriver: WalkSetting.UncontrollableSlideEnd, no stick).</summary>
	public static FaithSlipSetting Slip; public static FaithWalkSetting SlipEnd;
	/// <summary>The coil (Ctrl held early in a jump): the Coil Node's driver.</summary>
	public static FaithCoilSetting Coil;
	public static FaithWalkSetting Walk, Sprint;
	/// <summary>The slide (SlideDriver: WalkSetting.Slide; SlideUnlockDriver with Unlock.LongSlide: WalkSetting.UnlockSlide) and the crouch (CrouchWalkDriver).</summary>
	public static FaithWalkSetting Slide, LongSlide, Crouch;
	/// <summary>The missed attacks' walking drivers: MeleeMissWalkingDriver (WalkSetting.MeleeMiss, no stick) and MeleeMissRunningWalkingDriver (WalkSetting.MeleeMissRunning).</summary>
	public static FaithWalkSetting MeleeMiss, MeleeMissRunning;
	public static readonly Dictionary<string, FaithFallSetting> Falls = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>Every walking driver by name: its WalkSetting, and whether it reads the stick (AccelerationMagnitude bound): the pairs' slave drivers.</summary>
	public static readonly Dictionary<string, (FaithWalkSetting Setting, bool Stick, FaithWalkSetting Sprint)> WalkDrivers = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The named walking driver a nameless one ("Tag Instance", a sequence's own) is the same as: its WalkSetting, SprintSetting and stick; else its own name.</summary>
	public static string WalkingLike( AntPackage package, AntPackage.Item driver )
	{
		foreach ( var name in package.Names( "WalkingDriverAsset" ).ToList() )
			if ( name != driver.String( "__name" ) && package.Find( "WalkingDriverAsset", name ) is { Valid: true } o && new[] { "WalkSetting", "SprintSetting", "AccelerationMagnitude" }.All( f => o.Guid( f ) == driver.Guid( f ) ) ) return name;
		return driver.String( "__name" );
	}
	/// <summary>The Springboard Driver with her tweak (null until read).</summary>
	public static FaithSpringboardSetting Springboard;
	/// <summary>The wall-run drivers (WallrunDriverAsset: WallrunDriver, WallrunDriverLow, WallclimbDriver).</summary>
	public static readonly Dictionary<string, FaithWallrunSetting> Walls = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>Character.GravityY's default (-19.64 m/s^2).</summary>
	public static float Gravity = -19.64f;
	public static bool Ready => Walk is not null && Sprint is not null && Falls.Count > 0;

	public static void Read( FrostbiteFileSystem fs, AntPackage package )
	{
		FaithCurve Curve( AntPackage.Item s, string field )
		{
			var pts = s.Items( field );
			Vector2 V( AntPackage.Item pt, string n ) { var v = pt.Struct( n ); return new Vector2( v.Float( "x" ), v.Float( "y" ) ); }
			return new FaithCurve( pts.Select( q => V( q, "Position" ) ).ToArray(), pts.Select( q => V( q, "InTangent" ) ).ToArray(), pts.Select( q => V( q, "OutTangent" ) ).ToArray() );
		}
		FaithWalkSetting Setting( string name )
		{
			var s = package.Find( "WalkingSettingAsset", name ); if ( !s.Valid ) return null;
			return new FaithWalkSetting
			{
				Name = name, ForwardFriction = s.Float( "ForwardFriction" ), BackwardFriction = s.Float( "BackwardFriction" ), StrafeFriction = s.Float( "StrafeFriction" ),
				AboveMaximumSpeedDeceleration = s.Float( "AboveMaximumSpeedDecelerationFactor" ), DirectionalChange = s.Float( "DirectionalChangeFactor" ),
				TurnDeceleration = s.Float( "TurnDecelerationFactor" ), MaximumTime = s.Float( "MaximumTime" ), MaximumSpeed = s.Float( "MaximumSpeed" ),
				Speed = Curve( s, "SpeedCurve" ), MaximumSpeedCurve = Curve( s, "MaximumSpeedCurve" ),
			};
		}
		Walk = Setting( "WalkSetting.Walk" ); Sprint = Setting( "WalkSetting.Sprint" );
		Slide = Setting( "WalkSetting.Slide" ); LongSlide = Setting( "WalkSetting.UnlockSlide" ); Crouch = Setting( "WalkSetting.Crouch" );
		SlipEnd = Setting( "WalkSetting.UncontrollableSlideEnd" );
		var us = package.Find( "UncontrolledSlideDriveAsset", "UncontrolledSlideDriver" );
		Slip = us.Valid ? new FaithSlipSetting { Gravity = us.Float( "Gravity" ), MaxSlideSpeed = us.Float( "MaxSlideSpeed" ), MaxStrafeSpeed = us.Float( "MaxStrafeSpeed" ), InitialSpeedLoss = us.Float( "InitialSpeedLoss" ), DetectedExitRayLength = us.Float( "DetectedExitRayLength" ) } : null;
		MeleeMiss = Setting( "WalkSetting.MeleeMiss" ); MeleeMissRunning = Setting( "WalkSetting.MeleeMissRunning" );
		WalkDrivers.Clear();
		foreach ( var dn in package.Names( "WalkingDriverAsset" ).ToList() )
		{
			var wd = package.Find( "WalkingDriverAsset", dn );
			if ( package.Find( wd.Guid( "WalkSetting" ) ) is { Valid: true } ws && Setting( ws.String( "__name" ) ) is { } st )
				WalkDrivers[dn] = (st, wd.Guid( "AccelerationMagnitude" ) != default, wd.Guid( "IsSprinting" ) != default && package.Find( wd.Guid( "SprintSetting" ) ) is { Valid: true } ss ? Setting( ss.String( "__name" ) ) : null);
		}
		if ( package.Find( "FloatAsset", "Character.GravityY" ) is { Valid: true } g ) Gravity = g.Float( "Default" );

		Falls.Clear();
		foreach ( var name in new[] { "JumpStillDriver", "JumpVerySlowDriver", "JumpSlowDriver", "JumpMediumDriver", "JumpFastDriver", "FallingDriver", "JumpCrouchDriver", "WallrunJumpDriver", "HangAndPipeJumpDriver", "WallclimbJump180Driver", "JumpSwingAroundCornerDriver", "BarJumpDriver", "BarTurnedJumpDriver", "SwingJumpDriver" } )
		{
			var d = package.Find( "FallingDriverAsset", name );
			if ( !d.Valid ) for ( d = package.Find( "SwingJumpDriverAsset", name ); d.Valid && d.TypeName != "FallingDriverAsset"; ) d = d.Base;   // its fields are its base's
			if ( !d.Valid ) continue;
			Falls[name] = new FaithFallSetting { Name = name, JumpHeight = d.Float( "JumpHeight" ), ForwardSpeed = d.Float( "ForwardSpeed" ), AssistDistance = d.Float( "AllowedJumpAssistDistance" ), AssistPenalty = d.Float( "JumpAssistPenalty" ), MaxFallingSpeed = d.Float( "MaxFallingSpeed" ), AirControlSpeed = d.Float( "AirControlSpeed" ), AirControlMaximumAngle = d.Float( "AirControlMaximumAngle" ) , UseLookDirAngleLimit = d.Float( "UseLookDirAngleLimit" ) };
			if ( package.Find( d.Guid( "GravityY" ) ) is { Valid: true } gy && gy.String( "__name" ) is { } gyName && gyName != "Character.GravityY" ) Falls[name].GravityY = gy.Float( "Default" );
		}
		// the Springboard Driver (a FallingDriver): its take-off from her entry speed (0x142f49500), and her blueprint's tweak of it
		var sb = package.Find( "SpringboardDriverAsset", "Springboard Driver" );
		if ( sb.Valid )
		{
			var fb = sb.Base; for ( int k = 0; k < 4 && fb.Valid && fb.TypeName != "FallingDriverAsset"; k++ ) fb = fb.Base; if ( !fb.Valid ) fb = sb;
			Springboard = new FaithSpringboardSetting
			{
				Fall = new FaithFallSetting { Name = "Springboard Driver", MaxFallingSpeed = fb.Float( "MaxFallingSpeed" ), AirControlSpeed = fb.Float( "AirControlSpeed" ), AirControlMaximumAngle = fb.Float( "AirControlMaximumAngle" ), UseLookDirAngleLimit = fb.Float( "UseLookDirAngleLimit" ) },
				MinForward = sb.Float( "MinimumForwardSpeed" ), MaxForward = fb.Float( "ForwardSpeed" ), MinHeight = sb.Float( "MinimumJumpHeight" ), MaxHeight = fb.Float( "JumpHeight" ),
				MinScale = sb.Float( "MinimumSpeedScale" ), MaxScale = sb.Float( "MaximumSpeedScale" ),
			};
		}
		var coil = package.Find( "CoilDriverAsset", "Coil Driver" );
		Coil = coil.Valid ? new FaithCoilSetting { Height = coil.Float( "CoilHeight" ), BlendInTicks = coil.Float( "CoilBlendInTicks" ), MaxFallingSpeed = coil.Float( "MaxFallingSpeed" ) } : null;
		Walls.Clear();
		foreach ( var name in new[] { "WallrunDriver", "WallrunDriverLow", "WallclimbDriver" } ) if ( FaithWallrunSetting.Read( package, name ) is { } w ) Walls[name] = w;
		// her blueprint's tweaks, each naming its driver by AntRef (0x142f49350 takes them over the driver's own numbers)
		if ( fs.ReadEbx( "characters/faithcharacter" ) is { } bp )
			foreach ( var o in bp.Objects )
				if ( o?.Type == "FallingDriverSettings" && o["FallDriverMetricsAsset"] is EbxObject r && r["AssetGuid"] is Guid id && package.Export( id ) is { Valid: true } driver && Falls.TryGetValue( driver.String( "__name" ), out var f ) )
				{ f.ForwardSpeed = o.Get<float>( "ForwardSpeed" ); f.JumpHeight = o.Get<float>( "JumpHeight" ); f.AssistDistance = o.Get<float>( "AllowedJumpAssistDistance" ); f.AssistPenalty = o.Get<float>( "JumpAssistPenalty" ); }
		if ( Springboard is { } spr && fs.ReadEbx( "characters/faithcharacter" ) is { } bp2 )
			foreach ( var o in bp2.Objects.Where( o => o?.Type == "SpringboardDriverSettings" ) )
			{
				spr.MinForward = o.Get<float>( "MinimumForwardSpeed" ); spr.MaxForward = o.Get<float>( "MaximumForwardSpeed" ); spr.MinHeight = o.Get<float>( "MinimumJumpHeight" );
				spr.MaxHeight = o.Get<float>( "MaximumJumpHeight" ); spr.MinScale = o.Get<float>( "MinimumSpeedScale" ); spr.MaxScale = o.Get<float>( "MaximumSpeedScale" );
				spr.Fall.UseLookDirAngleLimit = o.Get<float>( "UseLookDirAngleLimit" );
			}
	}

	// ---- walking (0x142f10f40 and what it calls) ----

	/// <summary>
	/// The stick's angle as the walking and falling drivers use it (0x142f02520): 0 = right, pi/2 = ahead; within 0.314159 of ahead it is ahead,
	/// then rounded to one of 16 directions.
	/// </summary>
	public static float StickAngle( float ahead, float right )
	{
		float a = MathF.Atan2( ahead, right ); if ( a < 0 ) a += MathF.Tau;
		if ( a > 0 && MathF.Abs( a - MathF.PI / 2 ) <= 0.314159f ) a = MathF.PI / 2;
		return MathF.Floor( a * 16 / MathF.Tau + 0.5f ) * (MathF.Tau / 16);
	}

	/// <summary>How fast she may go with the stick this way: MaximumSpeed x MaximumSpeedCurve(0.5 (1 - ahead part)) (0x142ef61c0).</summary>
	public static float TargetSpeed( FaithWalkSetting s, float angle ) => s.MaximumSpeed * s.MaximumSpeedCurve.At( 0.5f * (1 - Math.Clamp( MathF.Sin( angle ), -1, 1 )) );

	/// <summary>The speeding up or slowing down along the stick (0x142f155b0, 0x142f15520).</summary>
	public static float Acceleration( FaithWalkSetting s, float speed, float target, float magnitude, float dt )
	{
		if ( speed <= target )
		{
			float t = s.Speed.Inverse( speed / s.MaximumSpeed );
			float a = s.Speed.Slope( t ) * s.MaximumSpeed / s.MaximumTime;
			return MathF.Min( a, MathF.Max( target - speed, 0 ) / dt );
		}
		if ( s.Speed.Slope( 0.5f ) < 0 ) return -s.AboveMaximumSpeedDeceleration * dt;
		float over = speed - target;
		return -MathF.Min( over / dt, over * s.AboveMaximumSpeedDeceleration * (1 - MathF.Sqrt( Math.Clamp( magnitude, 0, 0.75f ) )) );
	}

	/// <summary>
	/// One walking step (0x142ef61c0, 0x142ef7d30, 0x142ef76a0). velocity is horizontal (Y ignored); ahead and right are the body's horizontal
	/// axes; stick is the world direction the stick asks for, its length the stick's magnitude; turn the body's turn this step (radians).
	/// </summary>
	public static Vector3 WalkStep( FaithWalkSetting s, Vector3 velocity, Vector3 ahead, Vector3 right, Vector3 stick, float magnitude, float angle, float turn, float dt )
	{
		velocity.Y = 0; float speed = velocity.Length(); var acc = Vector3.Zero;
		bool input = magnitude > 1.5e-5f;
		if ( input )
		{
			float a = Acceleration( s, speed, TargetSpeed( s, angle ), magnitude, dt );
			var d = speed * stick - velocity; float dl = d.Length();
			var correct = dl > 0 ? MathF.Min( dl / dt, dl * s.DirectionalChange ) * (d / dl) : Vector3.Zero;
			acc = a * stick + correct - s.TurnDeceleration * MathF.Abs( turn ) * velocity;
		}
		float vf = Vector3.Dot( velocity, ahead ), vs = Vector3.Dot( velocity, right );
		if ( input ) { vf += Vector3.Dot( acc, ahead ) * dt; vs += Vector3.Dot( acc, right ) * dt; }
		else
		{
			float f = Vector3.Dot( acc, ahead ) > 0 ? s.ForwardFriction : s.BackwardFriction;
			vf *= 1 - MathF.Min( f * dt, 1 ); vs *= 1 - MathF.Min( s.StrafeFriction * dt, 1 );
			// only when slowing by friction (0x142ef76a0's no-input branch)
			if ( MathF.Abs( vf ) < 0.06f ) vf = 0; if ( MathF.Abs( vs ) < 0.06f ) vs = 0;
		}
		return vf * ahead + vs * right;
	}

	// ---- jumping and falling (0x142f4a280, 0x142f49190, 0x142f43fa0, 0x142f4bd80) ----

	/// <summary>Which jump: MovementSystem.JumpDatabase by horizontal speed (the directional ones only change the clip).</summary>
	public static string JumpDriver( float speed ) => speed < 0.5f ? "JumpStillDriver" : speed < 2 ? "JumpVerySlowDriver" : speed < 3.6f ? "JumpSlowDriver" : speed < 6.5f ? "JumpMediumDriver" : "JumpFastDriver";
}

/// <summary>A jump or fall in progress: the analytic arc of the falling driver, with air control.</summary>
public sealed class FaithArc
{
	public FaithFallSetting Setting; public Vector3 Start, Dir, TakeOffDir; public float Speed, Up, Time, Gravity;
	/// <summary>
	/// The jump assist (0x142f4a280, read 2026-12-20): a second arc, the same take-off from the jump ledge (MovementSystem.Obstacle.Position
	/// of an AssistLedge); while set, her place is her own arc blended into it by min(t / ApexTime, 1) (0x142f49190), the clock runs at
	/// TimeScale (0x142f4d790) and air control turns both (0x142f43fa0). A new arc after a hit drops it (0x142f46940).
	/// </summary>
	public FaithArc Ledge; public float ApexTime, TimeScale = 1;
	/// <summary>
	/// s&amp;box compat layer, not the game's: the horizontal speed (m/s) of the moving thing she left, which the whole arc goes along with, in
	/// real time (the assist's slower clock is not its). Dir, Speed and air control stay hers against that thing.
	/// </summary>
	public Vector3 Carry;
	Vector3 Carried( float t ) => Carry * (TimeScale > 1e-3f ? t / TimeScale : t);

	/// <summary>
	/// The assist at take-off (0x142f4a280): with a jump ledge within the driver's AllowedJumpAssistDistance of her (3D), or behind her
	/// (dot(direction, ledge - her) &lt; 0): the ledge arc, apex time sqrt(2 JumpHeight / |gravity|), clock scale
	/// 1 / ((JumpAssistPenalty - 1) * clamp(distance / AllowedJumpAssistDistance, 0, 1) + 1).
	/// </summary>
	public bool Assist( Vector3 ledge, Vector3 at )
	{
		var to = ledge - at; float dist = to.Length(); bool behind = Vector3.Dot( Dir, to ) < 0;
		if ( !(dist < Setting.AssistDistance || behind) ) return false;
		float ratio = Setting.AssistDistance > 0 ? Math.Clamp( dist / Setting.AssistDistance, 0, 1 ) : 1;
		Ledge = new FaithArc { Setting = Setting, Start = ledge, Dir = Dir, TakeOffDir = TakeOffDir, Speed = Speed, Up = Up, Gravity = Gravity };
		ApexTime = MathF.Sqrt( MathF.Max( 0, 2 * Setting.JumpHeight / MathF.Abs( Gravity ) ) );
		TimeScale = 1 / ((Setting.AssistPenalty - 1) * ratio + 1);
		return true;
	}

	/// <summary>
	/// Takes off from here (0x142f4a280 with 0x142f49ac0): where she looks when standing, or when her look is within the driver's
	/// UseLookDirAngleLimit of her running direction (clamped 0..180: the wall-run jump's 180 always takes the look, 0 never), else along
	/// her horizontal velocity; ForwardSpeed &lt;= 0 keeps her speed.
	/// </summary>
	public static FaithArc Begin( FaithFallSetting s, Vector3 at, Vector3 velocity, Vector3 look, float gravity )
	{
		gravity = s.GravityY ?? gravity;   // the driver's own GravityY game state (JumpCrouchDriver: Character.LowGravity)
		var h = velocity with { Y = 0 }; float speed = h.Length();
		var flatLook = look with { Y = 0 }; flatLook = flatLook.LengthSquared() > 1e-10f ? Vector3.Normalize( flatLook ) : Vector3.UnitZ;
		var dir = speed > 1.5e-5f ? h / speed : flatLook;
		if ( speed > 1.5e-5f )
		{
			float angle = MathF.Acos( Math.Clamp( Vector3.Dot( dir, flatLook ), -1, 1 ) ) * 57.29578f, limit = Math.Clamp( s.UseLookDirAngleLimit, 0, 180 );
			if ( angle < limit ) dir = flatLook;
		}
		float forward = s.ForwardSpeed > 0 ? s.ForwardSpeed : speed;
		return new FaithArc { Setting = s, Start = at, Dir = dir, TakeOffDir = dir, Speed = forward, Up = MathF.Sqrt( MathF.Max( 0, -2 * gravity * s.JumpHeight ) ), Gravity = gravity };
	}

	/// <summary>Where the arc is at time t: falling speed held at MaxFallingSpeed once it gets there (0x142f49190).</summary>
	public Vector3 At( float t )
	{
		var own = Own( t ); if ( Ledge is null ) return own + Carried( t );
		float w = ApexTime > 1.5e-5f ? MathF.Min( t / ApexTime, 1 ) : 1;
		return own + (Ledge.Own( t ) - own) * w + Carried( t );
	}

	Vector3 Own( float t )
	{
		float t1 = MathF.Max( 0, -(Up + Setting.MaxFallingSpeed) / Gravity ), ta = MathF.Min( t1, t ), tb = MathF.Max( 0, t - t1 );
		float y = Up * ta + 0.5f * Gravity * ta * ta - Setting.MaxFallingSpeed * tb;
		return Start + Dir * Speed * t + new Vector3( 0, y, 0 );
	}

	/// <summary>
	/// Air control (0x142f43fa0): the direction turns toward where the stick points, at most AirControlSpeed / distance-from-take-off
	/// radians a second (a sideways drift of AirControlSpeed m/s about the take-off), and kept within AirControlMaximumAngle of the take-off
	/// direction while inside it.
	/// </summary>
	public void Steer( Vector3 stickDir, Vector3 here, float dt )
	{
		var flat = stickDir with { Y = 0 }; if ( flat.LengthSquared() <= 1.5e-5f ) return;
		var gone = here - Start - Carried( Time ); gone.Y = 0; float dist = gone.Length(); if ( dist <= 1.5e-5f ) return;
		static float Yaw( Vector3 v ) => MathF.Atan2( v.Z, v.X );
		static float Wrap( float a ) { while ( a > MathF.PI ) a -= MathF.Tau; while ( a < -MathF.PI ) a += MathF.Tau; return a; }
		float want = Yaw( flat ), now = Yaw( Dir ), orig = Yaw( TakeOffDir ), max = dt * Setting.AirControlSpeed / dist;
		float yaw = now + Math.Clamp( Wrap( want - now ), -max, max );
		float cone = Setting.AirControlMaximumAngle * 0.0174532924f;
		if ( MathF.Abs( Wrap( now - orig ) ) <= cone ) yaw = orig + Math.Clamp( Wrap( yaw - orig ), -cone, cone );
		Dir = new Vector3( MathF.Cos( yaw ), 0, MathF.Sin( yaw ) );
		if ( Ledge is not null ) Ledge.Dir = Dir;
	}
}
