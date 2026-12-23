using System;
using Frostbite3.Formats;
using Sandbox;
using SysMatrix = System.Numerics.Matrix4x4;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.Base;

/// <summary>
/// A Frostbite level as a map: what the shared components read of it now (the grade, the sun's flare, the haze, the exposure meter's
/// range, the unit factor, the time of day's light groups). The game's level component derives from it and loads and runs the level
/// (Catalyst: CatalystLevel). One per scene.
/// </summary>
public abstract class FrostbiteLevel : Component
{
	/// <summary>What nobody sees and nobody goes through. Enemies look through it (IgnorePamOBBCollisionVolumes), and bullets go through as well (ours).</summary>
	internal const string Invisible = "catalyst_invisible";

	/// <summary>
	/// The game's units -> s&amp;box's: every light source of the level (sun, sky, fog, ambient, lamps, emission) is multiplied by this
	/// and the exposure range is divided by it (CatalystLevel sets it: its noon sun equals s&amp;box's standard sun).
	/// </summary>
	protected float unitScale = 1f;
	/// <summary>The current game-to-s&amp;box unit factor (read-only; see the field).</summary>
	[Property, Group( "Exposure" ), ReadOnly] public float UnitScale => unitScale;

	/// <summary>The balls of lit haze round lamps, over courtyards and above the skyline (<see cref="FrostbiteVolumes"/>).</summary>
	[Property, Group( "Lights" )] public bool Volumetrics { get; set; } = true;
	/// <summary>
	/// How strong the haze is. The game's numbers are multiplied with something outside its shader that is not known; taken as they are, the great balls over the
	/// skyline were half as bright again as white (user report 2026-12-17). So this is ours: about 1 / pi, what would make light given off a brightness seen.
	/// </summary>
	[Property, Group( "Lights" ), Range( 0, 1 )] public float VolumetricsStrength { get; set; } = 0.3f;
	internal readonly Dictionary<string, List<GlowBall>> Balls = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>What <see cref="FrostbiteFlares"/> draws now.</summary>
	internal FlareValues FlareNow { get; set; }
	/// <summary>What <see cref="FrostbiteGrade"/> grades with now.</summary>
	internal GradeValues GradeNow { get; set; }

	/// <summary>Seconds into the day.</summary>
	internal virtual float Clock => 0;
	/// <summary>How much of a light group the time of day lets through now, 1 for all.</summary>
	internal virtual float GroupNow( int group ) => 1;
	/// <summary>What the sound that drives a light gives now (a club's beat), if it gives anything.</summary>
	internal virtual float? Beat( LightDrive drive ) => null;
	/// <summary>A flare shader of the game's, as the flares draw it.</summary>
	internal virtual object FlareLook( string shader ) => null;
	/// <summary>The exposure meter's range now, in log2 of luminance, and its scale; false when the level has none.</summary>
	internal virtual bool MeterRange( out float logMin, out float logMax, out float meterScale ) { logMin = logMax = 0; meterScale = 1; return false; }

	/// <summary>
	/// A Frostbite placement matrix (rows right, up, forward, translation) as an s&amp;box transform.
	/// The axes map (x, y, z) -> (z, x, y), a rotation, so s&amp;box X = forward, Y = right, Z = up.
	/// A mirrored placement (negative determinant) keeps its reflection as a negative Y scale.
	/// </summary>
	internal static Transform ToTransform( SysMatrix m )
	{
		var right = MeshSetModelLoader.ToSbox( new SysVec3( m.M11, m.M12, m.M13 ) );
		var up = MeshSetModelLoader.ToSbox( new SysVec3( m.M21, m.M22, m.M23 ) );
		var forward = MeshSetModelLoader.ToSbox( new SysVec3( m.M31, m.M32, m.M33 ) );
		var position = MeshSetModelLoader.ToSbox( m.Translation ) * MeshSetModelLoader.MetresToUnits;
		var scale = new Vector3( forward.Length, right.Length, up.Length );
		if ( m.GetDeterminant() < 0 ) scale.y = -scale.y;
		return new Transform( position, Rotation.LookAt( forward.Normal, up.Normal ), scale );
	}
}
