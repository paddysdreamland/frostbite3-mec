using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// The stars and the moon of a visual environment: SkyCelestialMulti, -Single and -RotationComponentData. They hang on one
/// sphere that turns round its axis with the clock, as the sun does. Directions are Frostbite's, Y up.
///
/// How a longitude lies to the axis is not written down. Measured on two screenshots of the game (user, 2026-12-16): the sphere
/// turns round the sun's axis (RotationPlaneNormal; the component has one of its own, 8 degrees off, with which the moon would
/// stand 6 degrees too high), and then the moon's picture is a degree from where it stands there, two at most from the
/// direction of its light all night, and its face matches at a turn of 150 degrees where the data says 147.
/// </summary>
public sealed class NightSky
{
	public Vector3 Axis = Vector3.UnitY;
	public string MoonTexture, StarTexture;
	public Vector3 MoonTint, StarTint;
	public Vector2 MoonScale;                     // the width and height of the picture, seen from a distance of 1
	float moonLongitude, moonLatitude, moonTurn;
	public int StarGrid = 1;                      // the star texture has this many pictures across and down

	/// <summary>
	/// Where a star stands on the sphere, how wide it is at a distance of 1, and which picture it has. The game's scale
	/// for them is half the width, unlike the moon's: 45 stars on a screenshot with a known field of view are 1 to 3 pixels wide at
	/// half their brightness and nearly white, which the plain number misses by half in both.
	/// </summary>
	public readonly List<(Vector3 At, float Size, int Picture)> Stars = new();

	public static NightSky Read( FrostbiteFileSystem fs, string visualEnvironment )
	{
		if ( fs.ReadEbx( visualEnvironment ) is not { } p ) return null;
		EbxObject Part( string type ) => p.Objects.FirstOrDefault( o => o?.Type == type && o.Get<bool>( "Enable", true ) );
		static float F( EbxObject o, string n, string axis = null ) => Convert.ToSingle( axis is null ? o[n] : o.Get<EbxObject>( n )?[axis] ?? 0f );
		static Vector3 V( EbxObject o, string n ) => new( F( o, n, "x" ), F( o, n, "y" ), F( o, n, "z" ) );
		string Texture( EbxObject o ) => o["Texture"] is EbxPointer { Kind: EbxPointerKind.External } t && fs.EbxByGuid.TryGetValue( t.FileGuid, out var name ) ? name : null;
		const float degrees = MathF.PI / 180;

		var sky = new NightSky();
		if ( Part( "SkyCelestialRotationComponentData" ) is { } turn && V( turn, "RotationAxis" ) is var axis && axis.LengthSquared() > 1e-6f ) sky.Axis = Vector3.Normalize( axis );
		if ( Part( "SkyCelestialSingleComponentData" ) is { } moon )
		{
			sky.MoonTexture = Texture( moon ); sky.MoonTint = V( moon, "Tint" ); sky.MoonScale = new( F( moon, "Scale", "x" ), F( moon, "Scale", "y" ) );
			sky.moonLongitude = F( moon, "Longitude" ) * degrees; sky.moonLatitude = F( moon, "Latitude" ) * degrees; sky.moonTurn = F( moon, "Rotation" ) * degrees;
		}
		if ( Part( "SkyCelestialMultiComponentData" ) is { } stars )
		{
			sky.StarTexture = Texture( stars ); sky.StarTint = V( stars, "Tint" ); sky.StarGrid = Math.Max( (int)F( stars, "UVGrid", "x" ), 1 );
			// the game's own random numbers are not known, so these stand elsewhere than its own: as many, as large, spread the same way
			var random = new Random( (int)F( stars, "RandomSeed" ) ); int count = Convert.ToInt32( stars.Get<EbxObject>( "QuadCount" )?["Ultra"] ?? 0 );
			float low = F( stars, "NadirStop" ), high = F( stars, "ZenithStop" ), small = F( stars, "MinScale" ), large = F( stars, "MaxScale" ), scale = F( stars, "ScaleMultiplier" );
			for ( int i = 0; i < count; i++ )
			{
				float y = low + (high - low) * random.NextSingle(), round = random.NextSingle() * MathF.Tau, out_ = MathF.Sqrt( MathF.Max( 1 - y * y, 0 ) );
				sky.Stars.Add( (new( out_ * MathF.Sin( round ), y, out_ * MathF.Cos( round ) ), (small + (large - small) * random.NextSingle()) * scale * 2, random.Next( sky.StarGrid * sky.StarGrid )) );
			}
		}
		return sky;
	}

	/// <summary>From the sphere to the sky at a time of day (seconds since midnight).</summary>
	public Quaternion Turned( float seconds )
	{
		var side = Vector3.Cross( Vector3.UnitY, Axis );
		var upright = side.LengthSquared() < 1e-8f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle( Vector3.Normalize( side ), MathF.Acos( Math.Clamp( Axis.Y, -1, 1 ) ) );
		// and half a turn round, as the sun and the moon are (TimeOfDay.SunDirection)
		return Quaternion.CreateFromAxisAngle( Vector3.UnitY, MathF.PI ) * Quaternion.CreateFromAxisAngle( Axis, MathF.PI - seconds / 86400f * MathF.Tau ) * upright;
	}

	/// <summary>The moon's picture at a time of day: where its middle is, and which way its right and its top point.</summary>
	public (Vector3 At, Vector3 Right, Vector3 Up) Moon( float seconds )
	{
		float c = MathF.Cos( moonLatitude ); var at = new Vector3( MathF.Sin( moonLongitude ) * c, MathF.Sin( moonLatitude ), MathF.Cos( moonLongitude ) * c );
		var right = Vector3.Normalize( Vector3.Cross( at, Vector3.UnitY ) ); var up = Vector3.Cross( right, at ); var q = Turned( seconds );
		float cos = MathF.Cos( moonTurn ), sin = MathF.Sin( moonTurn );
		return (Vector3.Transform( at, q ), Vector3.Transform( right * cos + up * sin, q ), Vector3.Transform( up * cos - right * sin, q ));
	}

	public const int Cells = 16, Deep = 8;

	/// <summary>
	/// The stars by where they are, for a shader that asks about one direction: a grid of Cells x Cells over the sphere folded into a
	/// square (an octahedron), a row of the table for each star in a cell. xyz where it stands, w its picture and, behind the point, its size.
	/// </summary>
	public Vector4[] Table()
	{
		var table = new Vector4[Cells * Cells * Deep]; var filled = new int[Cells * Cells];
		foreach ( var (at, size, picture) in Stars )
		{
			var right = Vector3.Normalize( Vector3.Cross( Vector3.UnitY, at ) ); var up = Vector3.Cross( at, right ); var cells = new HashSet<int>();
			foreach ( var (x, y) in new[] { (0, 0), (-1, -1), (1, -1), (-1, 1), (1, 1) } ) cells.Add( Cell( Vector3.Normalize( at + (right * x + up * y) * (size / 2) ) ) );
			foreach ( int cell in cells ) if ( filled[cell] < Deep ) table[filled[cell]++ * Cells * Cells + cell] = new( at, picture + size );
		}
		return table;
	}

	static int Cell( Vector3 d )
	{
		d /= MathF.Abs( d.X ) + MathF.Abs( d.Y ) + MathF.Abs( d.Z ); float x = d.X, y = d.Z;
		if ( d.Y < 0 ) (x, y) = ((1 - MathF.Abs( d.Z )) * (d.X < 0 ? -1 : 1), (1 - MathF.Abs( d.X )) * (d.Z < 0 ? -1 : 1));
		return Math.Clamp( (int)((y + 1) / 2 * Cells), 0, Cells - 1 ) * Cells + Math.Clamp( (int)((x + 1) / 2 * Cells), 0, Cells - 1 );
	}
}
