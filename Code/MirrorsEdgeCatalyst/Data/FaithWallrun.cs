using System;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

// Inside the namespace on purpose (as FaithDrivers.cs): the s&box vectors must not win here.
using System.Numerics;
using Frostbite3.Formats;

// Faith's wall-run driver (WallrunDriverAsset: the wall-run, the low wall-run and the wall-climb share it), written after what the game's
// code does (traced 2026-12-20 from the user's dump: start 0x142f1fd10, velocity 0x142ef7890, update 0x142f11ad0; facts and offsets in
// C:\FrostbitePort\reference\faith_map\FAITH_MAP.md section 2f). Our own code: only the rules, no translation. Metres, seconds; Y up.

/// <summary>A WallrunDriverAsset's tuning, as the animation package holds it.</summary>
public sealed class FaithWallrunSetting
{
	public string Name;
	public float MinLength, MaxLength, Height, PostApexHeight, Falloff, VerticalFalloff, SecondHeight, SecondPostApexHeight, SecondFalloff;
	public float Time, AlignTime, ApexTime, SecondTime, SecondAlignTime, SecondApexTime, MaximumAngleDelta, RotationSpeed;

	public static FaithWallrunSetting Read( AntPackage package, string name )
	{
		var d = package.Find( "WallrunDriverAsset", name ); if ( !d.Valid ) return null;
		return new FaithWallrunSetting
		{
			Name = name, MinLength = d.Float( "MinWallrunLength" ), MaxLength = d.Float( "MaxWallrunLength" ), Height = d.Float( "WallrunHeight" ),
			PostApexHeight = d.Float( "WallrunPostApexHeight" ), Falloff = d.Float( "PostApexCurveFalloffStrength" ),
			VerticalFalloff = d.Float( "VerticalPostApexCurveFalloffStrength" ), SecondHeight = d.Float( "SecondWallrunHeight" ),
			SecondPostApexHeight = d.Float( "SecondWallrunPostApexHeight" ), SecondFalloff = d.Float( "SecondPostApexCurveFalloffStrength" ),
			Time = d.Float( "WallrunTime" ), AlignTime = d.Float( "AlignTime" ), ApexTime = d.Float( "WallrunApexTime" ),
			SecondTime = d.Float( "SecondWallrunTime" ), SecondAlignTime = d.Float( "SecondAlignTime" ), SecondApexTime = d.Float( "SecondWallrunApexTime" ),
			MaximumAngleDelta = d.Float( "MaximumAngleDelta" ), RotationSpeed = d.Float( "RotationSpeed" ),
		};
	}
}

/// <summary>A wall-run (or wall-climb) in progress: the driver's start values and its velocity each tick.</summary>
public sealed class FaithWallrun
{
	/// <summary>The wall side: 1 Wall (a wall-climb), 3 WallRight, 4 WallLeft (MovementSystem.Obstacle.Type).</summary>
	public int Side;
	public Vector3 Normal, PlanePoint, Along;
	public float AlignTime, Time, ApexTime, Falloff, PostApex, Speed, Rise, RiseSpeed, Elapsed, MaximumAngleDelta, RotationSpeed;
	public bool Second;

	/// <summary>
	/// The start (0x142f1fd10): the wall's plane 0.32 m out from it; the timing and heights of the first or the second wall-run in a row;
	/// the speed along the wall chosen so the run lasts MinWallrunLength..MaxWallrunLength; the rise left after what the jump already rose.
	/// </summary>
	public static FaithWallrun Begin( FaithWallrunSetting s, int side, Vector3 normal, Vector3 position, Vector3 feet, float jumpStartY, Vector3 velocity, int runsBefore )
	{
		bool second = runsBefore + 1 > 1;
		var r = new FaithWallrun { Side = side, Normal = normal, PlanePoint = position + normal * 0.32f, Second = second };
		r.AlignTime = (second ? s.SecondAlignTime : s.AlignTime) / 60;
		r.Time = (second ? s.SecondTime : s.Time) / 60;
		r.ApexTime = (second ? s.SecondApexTime : s.ApexTime) / 60;
		r.Falloff = side == 1 ? s.VerticalFalloff : second ? s.SecondFalloff : s.Falloff;
		float height = second ? s.SecondHeight : s.Height; r.PostApex = second ? s.SecondPostApexHeight : s.PostApexHeight;
		var along = Vector3.Cross( Vector3.UnitY, normal ); if ( along.LengthSquared() > 1e-8f ) along = Vector3.Normalize( along ); // cross(up, n), negated for WallRight
		r.Along = side == 3 ? -along : along;
		r.MaximumAngleDelta = s.MaximumAngleDelta; r.RotationSpeed = s.RotationSpeed * MathF.PI / 180;
		// how long the run lasts: the apex time, then the fall of the rise under the post-apex pull 2 P / (T - Ta)^2
		float pull = 2 * r.PostApex / MathF.Max( 1e-4f, (r.Time - r.ApexTime) * (r.Time - r.ApexTime) );
		float total = r.ApexTime + MathF.Sqrt( MathF.Max( 0, 2 * height / MathF.Max( 1e-4f, pull ) ) );
		float scale = MathF.Abs( total ) > 1.19209e-07f ? 1 / total : 1;
		float flat = new Vector2( velocity.X, velocity.Z ).Length();
		r.Speed = MathF.Min( MathF.Max( flat, scale * s.MinLength ), scale * s.MaxLength );
		r.Rise = MathF.Max( 0, height - MathF.Abs( feet.Y - jumpStartY ) );
		r.RiseSpeed = MathF.Max( 0, velocity.Y );
		return r;
	}

	/// <summary>
	/// The velocity for the tick that ends at Elapsed (0x142ef7890): onto the wall's plane over what is left of the align time, along the
	/// wall at the run's speed, and up: to the apex a smooth rise R(t) = v0 t + a t^2 / 2 + b t^3 / 3 reaching the rise left with no vertical
	/// speed at the apex; after it down at P s f^(s - 1), f the share of the time after the apex.
	/// </summary>
	public Vector3 Velocity( Vector3 at, float dt )
	{
		var v = Vector3.Zero;
		float gap = Vector3.Dot( PlanePoint - at, Normal );
		if ( gap * gap > 0 ) v += Normal * gap / MathF.Max( AlignTime - Elapsed, dt );
		v += Along * Speed; // (WallrunDriverLow / WallclimbDriver: the wall-climb's lengths are 0, so it does not move along)
		float t = Elapsed; float up;
		if ( ApexTime > 1.52588e-05f && t < ApexTime )
		{
			float T = ApexTime, v0 = RiseSpeed, h = Rise;
			float b = (v0 * T - 2 * h) * 3 / (T * T * T), a = (-v0 - T * b * T) / T;
			float R( float x ) => MathF.Min( h, a * x * x * 0.5f + v0 * x + b * x * x * x / 3 );
			up = (R( t ) - R( MathF.Max( 0, t - dt ) )) / dt;
		}
		else
		{
			float f = MathF.Min( 1, (t - ApexTime) / MathF.Max( 1e-4f, Time - ApexTime ) );
			up = -PostApex * Falloff * MathF.Pow( MathF.Max( 0, f ), Falloff - 1 );
		}
		return v + new Vector3( 0, up, 0 );
	}
}
