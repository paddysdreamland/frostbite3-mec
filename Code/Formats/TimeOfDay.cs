using System;
using System.Collections.Generic;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>Frostbite's AudioCurve (used for time-of-day curves): points (X, Y, slope K), Linear or Smooth.</summary>
public class FbCurve
{
	public readonly List<(float X, float Y, float K)> Points = new();
	public bool Smooth;

	public static FbCurve Read( EbxObject curve )
	{
		var c = new FbCurve();
		if ( curve is null ) return c;
		foreach ( EbxObject p in curve.List( "Points" ) )
			c.Points.Add( (p.Get<float>( "X" ), p.Get<float>( "Y" ), p.Get<float>( "K" )) );
		c.Smooth = curve.Get<EbxEnum>( "CurveType" ).Name == "AudioCurveType_Smooth";
		return c;
	}

	/// <summary>
	/// Clamped at the ends. Linear joins the points; Smooth is a cubic Hermite using K as the slope
	/// (K matches the segment slopes on the linear curves, e.g. OutdoorLightScale's 0.8 over 0 -> 0.6
	/// in 0.75 h). Frostbite's own evaluator is engine code; this is the natural reading.
	/// </summary>
	public float Evaluate( float x )
	{
		if ( Points.Count == 0 ) return 0;
		if ( x <= Points[0].X ) return Points[0].Y;
		if ( x >= Points[^1].X ) return Points[^1].Y;
		for ( int i = 0; i < Points.Count - 1; i++ )
		{
			var (x0, y0, k0) = Points[i];
			var (x1, y1, k1) = Points[i + 1];
			if ( x > x1 ) continue;
			float dx = x1 - x0;
			float t = dx > 0 ? (x - x0) / dx : 0;
			if ( !Smooth ) return y0 + (y1 - y0) * t;
			float t2 = t * t, t3 = t2 * t;
			return (2 * t3 - 3 * t2 + 1) * y0 + (t3 - 2 * t2 + t) * k0 * dx + (-2 * t3 + 3 * t2) * y1 + (t3 - t2) * k1 * dx;
		}
		return Points[^1].Y;
	}
}

/// <summary>One TimeOfDaySwitch driving one batch group's IntensityMultiplier. Times in seconds since midnight.</summary>
public struct GroupSchedule
{
	public float On, Off, FadeIn, FadeOut;

	/// <summary>
	/// 1 inside [On, Off) (wrapping past midnight), ramping up over FadeIn after On and down over
	/// FadeOut before Off. Where Frostbite places the fade relative to On/Off is engine code; this
	/// keeps the switch fully off outside its window.
	/// </summary>
	public float Evaluate( float t )
	{
		const float Day = 86400;
		float span = Wrap( Off - On );
		if ( span <= 0 ) span = Day;
		float since = Wrap( t - On );
		if ( since >= span ) return 0;
		float up = FadeIn > 0 ? Math.Clamp( since / FadeIn, 0, 1 ) : 1;
		float down = FadeOut > 0 ? Math.Clamp( (span - since) / FadeOut, 0, 1 ) : 1;
		return MathF.Min( up, down );

		static float Wrap( float s ) => ((s % Day) + Day) % Day;
	}
}

/// <summary>
/// A level's day/night cycle, read from its time-of-day prefab (memory: catalyst-time-of-day):
/// the clock, the switch schedule per batch group, and the sun and moon logic.
/// </summary>
public class TimeOfDay
{
	public string Asset;
	public float FullDayDuration = 2880;  // real seconds per game day at rate 1
	public float DefaultTime = 43200;     // seconds since midnight
	public FbCurve ProgressionRate = new();
	public readonly Dictionary<int, GroupSchedule> Groups = new();

	// sun and moon
	public Vector3 RotationPlaneNormal = Vector3.UnitY;
	public float SunIntensity = 200, MoonIntensity = 3, MoonAngularOffset = 160, SunAzimuthOffset;
	public FbCurve OutdoorLightScale = new();

	/// <summary>djb2-xor, the hash Frostbite uses for field ids in property connections.</summary>
	static int Hash( string s ) { int h = 5381; foreach ( var c in s ) h = (h * 33) ^ (byte)c; return h; }

	/// <summary>The level's time-of-day prefab: the SpatialPrefabBlueprint under the level folder holding a TimeOfDayClock.</summary>
	public static TimeOfDay Find( FrostbiteFileSystem fs, string level )
	{
		var folder = level[..(level.LastIndexOf( '/' ) + 1)];
		foreach ( var (name, type) in fs.EbxRootType )
		{
			if ( type != "SpatialPrefabBlueprint" || !name.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) || !name.Contains( "timeofday" ) ) continue;
			var p = fs.ReadEbx( name );
			if ( p.Objects.Any( o => o.Type == "TimeOfDayClockEntityData" ) ) return Read( fs, name, p );
		}
		return null;
	}

	static TimeOfDay Read( FrostbiteFileSystem fs, string name, EbxPartition p )
	{
		var tod = new TimeOfDay { Asset = name };
		var clock = p.Objects.First( o => o.Type == "TimeOfDayClockEntityData" );
		tod.FullDayDuration = clock.Get<float>( "FullDayDuration" );
		tod.DefaultTime = clock.Get<float>( "DefaultTime" );
		tod.ProgressionRate = FbCurve.Read( clock.Get<EbxObject>( "TimeProgressionRate" ) );

		// switch.IntensityMultiplier -> BatchGroup.IntensityMultiplier
		int intensity = Hash( "IntensityMultiplier" );
		foreach ( EbxObject c in p.Root.List( "PropertyConnections" ) )
		{
			if ( c.Get<int>( "SourceFieldId" ) != intensity || c.Get<int>( "TargetFieldId" ) != intensity ) continue;
			var sw = p.Resolve( c["Source"] );
			var group = p.Resolve( c["Target"] );
			if ( sw?.Type != "TimeOfDaySwitchEntityData" || group?.Type != "BatchGroupEntityData" ) continue;
			tod.Groups[Convert.ToInt32( group["GroupID"] )] = new GroupSchedule
			{
				On = sw.Get<float>( "On" ),
				Off = sw.Get<float>( "Off" ),
				FadeIn = sw.Get<float>( "FadeInDuration" ),
				FadeOut = sw.Get<float>( "FadeOutDuration" ),
			};
		}

		// the sun/moon logic lives in a logic prefab the time-of-day prefab references
		foreach ( var o in p.Objects.Where( o => o.Type == "LogicPrefabReferenceObjectData" ) )
		{
			if ( o["Blueprint"] is not EbxPointer { Kind: EbxPointerKind.External } bp || !fs.EbxByGuid.TryGetValue( bp.FileGuid, out var lp ) ) continue;
			var logic = fs.ReadEbx( lp )?.Objects.FirstOrDefault( x => x.Type == "TimeOfDaySkyAndCelestialLogicEntityData" );
			if ( logic is null ) continue;
			var n = logic.Get<EbxObject>( "RotationPlaneNormal" );
			if ( n is not null ) tod.RotationPlaneNormal = Vector3.Normalize( new Vector3( n.Get<float>( "x" ), n.Get<float>( "y" ), n.Get<float>( "z" ) ) );
			tod.SunIntensity = logic.Get<float>( "SunIntensity" );
			tod.MoonIntensity = logic.Get<float>( "MoonIntensity" );
			tod.MoonAngularOffset = logic.Get<float>( "MoonAngularOffset" );
			tod.SunAzimuthOffset = logic.Get<float>( "SunAzimuthOffset" );
			tod.OutdoorLightScale = FbCurve.Read( logic.Get<EbxObject>( "OutdoorLightScale" ) );
			break;
		}
		return tod;
	}

	/// <summary>Game seconds per real second at this time of day.</summary>
	public float Rate( float seconds ) => 86400f / MathF.Max( FullDayDuration, 1 ) * ProgressionRate.Evaluate( seconds / 3600f );

	/// <summary>A batch group's intensity multiplier: 1 for groups no switch drives (group 0, and any other unscheduled id).</summary>
	public float GroupMultiplier( int group, float seconds ) => Groups.TryGetValue( group, out var s ) ? s.Evaluate( seconds ) : 1;

	/// <summary>
	/// Direction TO the sun (Frostbite space, Y up) at this time. The sun circles the plane whose
	/// normal is RotationPlaneNormal, highest at 12:00. Frostbite's celestial maths is engine code. Two screenshots of the game
	/// (user, 2026-12-16) with the moon over the far bridge, fitted to nine towers, show the circle half a turn round from the
	/// plain reading of that normal: direction, height and the moon's size then agree on one time of night.
	/// They agree just as well on a time as long before midnight with everything going the other way round, and that is how it goes
	/// (user report 2026-12-17; a store screenshot of a sunset had only fitted as a morning).
	/// </summary>
	public Vector3 SunDirection( float seconds ) => Celestial( MathF.PI - seconds / 86400f * MathF.Tau );

	/// <summary>Direction TO the moon: the sun's path, MoonAngularOffset degrees along.</summary>
	public Vector3 MoonDirection( float seconds ) => Celestial( MathF.PI - seconds / 86400f * MathF.Tau + MoonAngularOffset * MathF.PI / 180f );

	Vector3 Celestial( float angle )
	{
		var n = RotationPlaneNormal;
		// the highest point of the circle: world up projected into the plane
		var high = Vector3.UnitY - n * Vector3.Dot( Vector3.UnitY, n );
		high = high.LengthSquared() > 1e-6f ? Vector3.Normalize( high ) : Vector3.UnitX;
		var side = Vector3.Cross( n, high );
		var dir = high * MathF.Cos( angle ) + side * MathF.Sin( angle );
		if ( SunAzimuthOffset != 0 )
			dir = Vector3.Transform( dir, Quaternion.CreateFromAxisAngle( Vector3.UnitY, SunAzimuthOffset * MathF.PI / 180f ) );
		return Vector3.Normalize( new Vector3( -dir.X, dir.Y, -dir.Z ) );
	}
}
