using Sandbox;
using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Frostbite3.Base;

/// <summary>
/// The numbers the lifted shaders read that are the same for a whole scene and change while it runs: the exposure, the fog, the hour's colours, the
/// size of the light map's table. They reach the shaders in one small texture, not as values of their materials.
///
/// The renderer keeps a record of a material's values, writes another whenever one that comes from the scene has changed, and takes none of them back
/// for as long as s&amp;box runs. With the exposure and the hour among those values that was one to five megabytes a second in the city (measured
/// 2026-12-24), and at a gigabyte it draws nothing more. What a texture holds is no part of a record.
/// </summary>
public sealed class SceneValues : GameObjectSystem
{
	/// <summary>Every value's place in the texture. A new one goes at the end: the places are in the shaders' text, and what s&amp;box keeps of a compile counts for that text only.</summary>
	static readonly string[] names =
	{
		"CatalystLightmap_Info", "CatalystLightmap_Detail", "CatalystReflections_On", "MeEmissiveExposureScale", "CatalystUnit", "CatalystUsualExposure",
		"CatalystFog_Rayleigh", "CatalystFog_Mie", "CatalystFog_MieG", "CatalystFog_RayleighHeight", "CatalystFog_MieHeight", "CatalystFog_AirExtinction", "CatalystFog_MieExtinction",
		"CatalystFog_PlanetRadius", "CatalystFog_AtmosphereRadius", "CatalystFog_RayleighPolarization", "CatalystFog_MiePolarization", "CatalystFog_AerialPerspectiveScale",
		"CatalystFog_FogStartDistance", "CatalystFog_HeightFogColorMult", "CatalystFog_HeightFogColorAdd", "CatalystFog_MinHeightFogTransmittance", "CatalystFog_SunDirection",
		"CatalystFog_SunColor", "CatalystFog_MoonDirection", "CatalystFog_MoonColor", "CatalystFog_HorizonSunRayleigh", "CatalystFog_HorizonSunMie", "CatalystFog_HorizonMoonRayleigh",
		"CatalystFog_HorizonMoonMie", "CatalystFog_HeightFogEnable", "CatalystFog_HeightFogAltitude", "CatalystFog_HeightFogDepth", "CatalystFog_HeightFogVisibilityRange",
		"CatalystFog_HeightFogSoftness", "CatalystFog_FogEnable", "CatalystFog_MetresPerUnit", "CatalystFog_GroundAltitude",
	};
	/// <summary>Also set on the scene itself: the mount's own placeholder reads these there (mec/lightmap.slangh), and they hardly ever change. The fog's own shaders read the texture (mec/fog_scene.slangh; Tools/scenevalues.js).</summary>
	static readonly string[] both = { "CatalystLightmap_Info", "CatalystLightmap_Detail", "CatalystReflections_On" };
	const int Width = 64; const float Unset = -1e30f; const string Name = "FbSceneValues";

	/// <summary>What the shaders take for a light of 1 in the game's units, where nobody says otherwise (LiftContext.GlowAsDrawn).</summary>
	const float Unit = 0.0262f;

	readonly Vector4[] values = Enumerable.Repeat( new Vector4( Unset, 0, 0, 0 ), Width ).ToArray(); Texture texture; bool changed = true;

	public SceneValues( Scene scene ) : base( scene )
	{
		// In a view without an exposure of its own, what glows the same whatever the exposure (an Echo, a screen) is as bright as it
		// was drawn: the units of light taken back out. The city puts its own numbers over these.
		Put( "CatalystUnit", new( Unit, 0, 0, 0 ) ); Put( "CatalystUsualExposure", new( Unit, 0, 0, 0 ) );
		Send(); Listen( Stage.FinishUpdate, 100, Send, "Frostbite.SceneValues" );
	}

	/// <summary>A value's place: the engine's, then the game's own (<see cref="GameMount.SceneShaderValues"/>); -1 for one that is not here.</summary>
	static int PlaceOf( string name )
	{
		int at = Array.IndexOf( names, name ); if ( at >= 0 ) return at;
		if ( GameMount.Mounted is not GameMount { SceneShaderValues: { Count: > 0 } own } ) return -1;
		for ( int k = 0; k < own.Count && names.Length + k < Width; k++ ) if ( own[k] == name ) return names.Length + k;
		return -1;
	}

	/// <summary>Gives a scene's shaders a value. One that has no place in the texture is set as it always was, for whoever reads it.</summary>
	public static void Set( Scene scene, string name, Vector4 value )
	{
		if ( scene?.GetSystem<SceneValues>() is not { } own || !own.Put( name, value ) ) scene?.RenderAttributes.Set( name, value );
	}
	public static void Set( Scene scene, string name, Vector3 value )
	{
		if ( scene?.GetSystem<SceneValues>() is not { } own || !own.Put( name, new( value.x, value.y, value.z, 0 ) ) ) scene?.RenderAttributes.Set( name, value );
	}
	public static void Set( Scene scene, string name, float value )
	{
		if ( scene?.GetSystem<SceneValues>() is not { } own || !own.Put( name, new( value, 0, 0, 0 ) ) ) scene?.RenderAttributes.Set( name, value );
	}

	/// <summary>Whether that was all: not for a value the scene itself is to have too.</summary>
	bool Put( string name, Vector4 value )
	{
		int at = PlaceOf( name ); if ( at < 0 ) return false;
		if ( values[at] != value ) { values[at] = value; changed = true; }
		return Array.IndexOf( both, name ) < 0;
	}

	/// <summary>Once a frame, after everybody has set theirs.</summary>
	void Send()
	{
		if ( Application.IsHeadless || (!changed && texture.IsValid()) ) return;
		changed = false;
		if ( !texture.IsValid() ) Scene.RenderAttributes.Set( Name, texture = Texture.Create( Width, 1, ImageFormat.RGBA32323232F ).WithName( "frostbite_scene_values" ).WithDynamicUsage().WithData( new byte[Width * 16] ).Finish() );
		texture.Update<Vector4>( values.AsSpan(), 0, 0, Width, 1 );
	}

	public override void Dispose() { base.Dispose(); texture?.Dispose(); texture = null; }

	// ---------------------------------------------------------------- the shaders' side

	static readonly Regex Declared = new( @"(?m)^[ \t]*float(?<n>[34]?)[ \t]+(?<own>\w+)[ \t]*<[ \t]*Attribute\([ \t]*""(?<name>\w+)""[ \t]*\);[ \t]*Default[34]?\((?<d>[^)]*)\);[ \t]*>;" );
	const string Reads = "#ifndef FB_SCENE_VALUES_H\n#define FB_SCENE_VALUES_H\nTexture2D " + Name + " < Attribute( \"" + Name + "\" ); SrgbRead( false ); >;\n" +
		"float4 FbSceneValue( int k, float4 vElse ) { float4 v = " + Name + ".Load( int3( k, 0, 0 ) ); return v.x > -1e29 ? v : vElse; }\n#endif\n";

	/// <summary>
	/// A finished shader's text with these values read from the texture: the declaration of each becomes a name for its place there, with the declared
	/// default for a scene that never set it. Everything else in the text stays as it is.
	/// </summary>
	public static string Read( string text )
	{
		int last = -1;   // where the one before ended: the texture is declared once ahead of each run of them
		return Declared.Replace( text, m =>
		{
			int at = PlaceOf( m.Groups["name"].Value ); if ( at < 0 ) return m.Value;
			var d = m.Groups["d"].Value.Split( ',' ).Select( x => x.Trim() ).ToList(); while ( d.Count < 4 ) d.Add( "0" );
			string part = m.Groups["n"].Value switch { "" => ".x", "3" => ".xyz", _ => "" }, ahead = last >= 0 && !text[last..m.Index].Contains( '#' ) ? "" : Reads;
			last = m.Index + m.Length;
			return $"{ahead}#define {m.Groups["own"].Value} FbSceneValue( {at}, float4( {string.Join( ", ", d )} ) ){part}";
		} );
	}
}
