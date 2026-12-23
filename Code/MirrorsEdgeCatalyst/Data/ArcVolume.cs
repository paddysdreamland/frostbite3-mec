namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using System.Numerics;

/// <summary>
/// A custom arc volume (PamCustomArcEntityData, read 2026-12-22): a box in which a springboard (ArcType 0) or a swing (1) takes its own forward
/// speed and jump height. World space, metres, Y up: the entity's Transform under its prefabs, and its HalfExtents. 24 in the city's files
/// (19 springboards: 0.94 .. 4.7 m, 3.84 .. 9.83 m/s; 5 swings).
/// </summary>
public sealed class ArcVolume
{
	public Matrix4x4 Transform; public Vector3 HalfExtents; public float ForwardSpeed, JumpHeight; public int Type; public bool Bidirectional;

	/// <summary>
	/// The game's test (the client entity's vtable +0xd0, 0x1439b08a0): the point less the box's origin, put on its three axes, each divided by
	/// the FIRST axis's squared length (all three: the game's own), strictly inside the half extents (x along the first axis, y the second,
	/// z the third).
	/// </summary>
	public bool Holds( Vector3 p )
	{
		var r = new Vector3( Transform.M11, Transform.M12, Transform.M13 ); var u = new Vector3( Transform.M21, Transform.M22, Transform.M23 ); var f = new Vector3( Transform.M31, Transform.M32, Transform.M33 );
		float s = r.LengthSquared(); if ( s < 1e-12f ) return false; var d = p - Transform.Translation;
		float a = Vector3.Dot( d, r ) / s, b = Vector3.Dot( d, u ) / s, c = Vector3.Dot( d, f ) / s;
		return -HalfExtents.X < a && a < HalfExtents.X && -HalfExtents.Y < b && b < HalfExtents.Y && -HalfExtents.Z < c && c < HalfExtents.Z;
	}

	/// <summary>The direction test (0x1439b0b50): Bidirectional, or the direction along the box's third (forward) axis, dot &gt; 0.</summary>
	public bool Faces( Vector3 direction ) => Bidirectional || Vector3.Dot( direction, new Vector3( Transform.M31, Transform.M32, Transform.M33 ) ) > 0;
}
