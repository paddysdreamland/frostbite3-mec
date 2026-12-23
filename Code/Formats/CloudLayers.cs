using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>One layer of clouds, as a visual environment's SkyComponentData has it (CloudLayer1..., CloudLayer2...).</summary>
public sealed class CloudLayer
{
	public string Texture;
	public float Altitude, Tile, Alpha, Scattering, Absorption, Phase, Speed;
	/// <summary>Radians: the layer's own rotation and the wind's on top of it.</summary>
	public float Turn;

	/// <summary>How much of the light that a cloud takes out of its way it gives back.</summary>
	public float Albedo => Scattering + Absorption > 0 ? Scattering / (Scattering + Absorption) : 0;
}

/// <summary>
/// The clouds that are always over a level: the visual environments its LevelData places that set cloud layers, the one of higher
/// priority over the other, field by field. In SP_MainCity those are ve_tod_clouds_cirrus and ve_tod_clouds_cirrus_streaks;
/// the hours of the day have none.
///
/// How a layer lies over the sky was measured on two screenshots of the game (user, 2026-12-16), with the streaks of sky_03 in them:
/// flat, a point of it found by the direction alone, the picture repeating every Altitude / TileFactor (3.2 altitudes
/// measured, 3.33 by the number), turned by Rotation + CloudWindDirection (117.4 degrees measured, 118.4 by the numbers), no
/// shift across the streaks and one along them, which is the way they drift: CloudLayerSpeed is repeats of the picture a second
/// (two shots straight up ten seconds apart: 0.0994 of a repeat, for a speed of 0.01). The mask goes by height: its top is overhead,
/// its bottom the horizon. A cloud covers what is behind it by picture x mask x AlphaMul and is lit as its scattering,
/// absorption and phase say, within what the screenshot lets one tell.
/// </summary>
public sealed class CloudLayers
{
	/// <summary>The lower one first.</summary>
	public readonly List<CloudLayer> Layers = new();
	public string Mask;
	public Vector3 SunColor = Vector3.One;

	public static CloudLayers Read( FrostbiteFileSystem fs, string level )
	{
		if ( fs.ReadEbx( level ) is not { } p ) return null;
		var found = new List<(int Priority, EbxObject Sky)>();
		foreach ( var reference in p.Objects.Where( o => o?.Type == "VisualEnvironmentReferenceObjectData" && !o.Get<bool>( "Excluded" ) ) )
		{
			if ( reference["Blueprint"] is not EbxPointer { Kind: EbxPointerKind.External } b || fs.ReadEbx( b.FileGuid ) is not { } ve ) continue;
			var entity = ve.Objects.FirstOrDefault( o => o?.Type == "VisualEnvironmentEntityData" ); var sky = ve.Objects.FirstOrDefault( o => o?.Type == "SkyComponentData" );
			if ( entity is null || sky is null || !entity.Get<bool>( "Enabled", true ) || entity.Get<float>( "Visibility", 1 ) <= 0 || !sky.List( "PropertyOverrides" ).Contains( "CloudLayer1Texture" ) ) continue;
			found.Add( (Convert.ToInt32( entity["Priority"] ), sky) );
		}
		if ( found.Count == 0 ) return null;
		found.Sort( ( a, b ) => b.Priority.CompareTo( a.Priority ) );

		object Value( string field ) => found.Select( f => f.Sky ).FirstOrDefault( s => s.List( "PropertyOverrides" ).Contains( field ) )?[field] ?? found[^1].Sky[field];
		float F( string field ) => Convert.ToSingle( Value( field ) );
		string T( string field ) => Value( field ) is EbxPointer { Kind: EbxPointerKind.External } t && fs.EbxByGuid.TryGetValue( t.FileGuid, out var name ) ? name : null;
		var clouds = new CloudLayers { Mask = T( "CloudLayerMaskTexture" ) };
		if ( Value( "CloudLayerSunColor" ) is EbxObject c ) clouds.SunColor = new( c.Get<float>( "x" ), c.Get<float>( "y" ), c.Get<float>( "z" ) );
		foreach ( var n in new[] { "CloudLayer1", "CloudLayer2" } )
			if ( T( n + "Texture" ) is { } texture && F( n + "AlphaMul" ) > 0 )
				clouds.Layers.Add( new() { Texture = texture, Altitude = F( n + "Altitude" ), Tile = F( n + "TileFactor" ), Alpha = F( n + "AlphaMul" ), Scattering = F( n + "Scattering" ), Absorption = F( n + "Absorption" ),
					Phase = F( n + "Phase" ), Speed = F( n + "Speed" ), Turn = (F( n + "Rotation" ) + F( "CloudWindDirection" )) * MathF.PI / 180 } );
		clouds.Layers.Sort( ( a, b ) => a.Altitude.CompareTo( b.Altitude ) );
		return clouds.Layers.Count > 0 ? clouds : null;
	}
}
