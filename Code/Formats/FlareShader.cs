using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Frostbite3.Formats;

/// <summary>
/// A lens-flare shader of the game, for s&amp;box: its pixel shader as it is, translated on the player's machine, in a pass that puts
/// one picture over the screen. They are small and free of lighting, so none of ShaderLift's sorting of surfaces applies: what
/// goes in is a place on the picture and its opacity, what comes out is light.
/// </summary>
public sealed class FlareShader
{
	public string Text;
	public readonly List<(string Attribute, string Asset)> Textures = new();
	/// <summary>What a flare may set (Color ...), with the shader's own values for it.</summary>
	public readonly List<(string Name, float[] Default)> Parameters = new();

	public static FlareShader Read( FrostbiteFileSystem fs, ShaderLibrary library, string asset )
	{
		if ( !library.TryGet( asset, out var found ) || found.FirstOrDefault( x => x.Solution.Pixel is not null ) is not { Db: not null } use ) return null;
		var constants = use.Solution.PixelConstants; var flare = new FlareShader();
		string code = DxbcHlsl.Write( Dxbc.Read( use.Db.Bytecode( use.Solution.Pixel ).ToArray() ), out _ ).Replace( "\r\n", "\n" );
		int start = code.IndexOf( "void main(", StringComparison.Ordinal ), open = code.IndexOf( '{', start );
		string signature = Regex.Replace( code[start..open], @"\s*:\s*\w+(?=\s*[,)])", "" ).Replace( "void main(", "void FlareMain(" ), body = code[open..];
		bool Used( string name ) => Regex.IsMatch( body, $@"\b{name}\b" );

		var declared = new StringBuilder();
		foreach ( Match m in Regex.Matches( code[..start], @"Texture2D(?:<float4>)? (\w+) : register\(t(\d+)\);" ) )
		{
			int slot = int.Parse( m.Groups[2].Value ); string attribute = "FlareTexture" + slot;
			var bound = constants?.Textures.FirstOrDefault( t => t.Index == slot ); bool srgb = false;
			if ( bound is not null && fs.Res.TryGetValue( bound.Name.ToLowerInvariant(), out var res ) )
			{
				var t = TextureResource.Read( fs.Read( res ), res.ResMeta );
				srgb = TextureFormats.FromRenderFormat( t.PixelFormat )?.Srgb == true; flare.Textures.Add( (attribute, res.Name) );
			}
			declared.AppendLine( $"Texture2D {m.Groups[1].Value} < Attribute( \"{attribute}\" ); SrgbRead( {(srgb ? "true" : "false")} ); >;" );
		}
		static string Address( int mode ) => mode switch { 2 => "MIRROR", 3 or 4 => "CLAMP", _ => "WRAP" };
		foreach ( Match m in Regex.Matches( code[..start], @"SamplerState (\w+) : register\(s(\d+)\);" ) )
		{
			var s = constants?.Samplers.FirstOrDefault( x => x.Index == int.Parse( m.Groups[2].Value ) );
			declared.AppendLine( $"SamplerState {m.Groups[1].Value} < Filter( TRILINEAR ); AddressU( {Address( s?.AddressU ?? 1 )} ); AddressV( {Address( s?.AddressV ?? 1 )} ); >;" );
		}
		var setup = new StringBuilder();
		foreach ( Match m in Regex.Matches( code[..start], @"^\s+((?:float|bool|int|uint)\d?(?:x\d)?) (\w+)(\[\d+\])? : packoffset", RegexOptions.Multiline ) )
		{
			string type = m.Groups[1].Value, name = m.Groups[2].Value;
			if ( !Used( name ) ) continue;
			declared.AppendLine( $"static {type} {name}{m.Groups[3].Value};" );
			string from = name switch
			{
				"exposureMultipliers" => "float4( FlareScale.xxx, g_flToneMapScalarLinear > 0 ? rcp( g_flToneMapScalarLinear * FlareScale ) : 1 )",       // light goes into the frame as it is, the engine exposes it later; w undoes the exposure
				"outdoorLightIlluminanceAndSpecularScale" => "float4( FlareSunlight, 1 )",
				"screenSize" => "float4( g_vViewportSize, 1.0f / g_vViewportSize )",
				"time" => "g_flTime",
				"external_lensFlareCenterDist" => "i.vFlare.y",
				_ => null,
			};
			if ( from is null && name.StartsWith( "external_" ) )
			{
				string parameter = name["external_".Length..]; from = "Flare_" + parameter;
				declared.AppendLine( $"float4 {from} < Attribute( \"{from}\" ); >;" );
				from += type.StartsWith( "bool" ) ? ".x > 0.5f" : type.Length > 5 && type[5] is >= '2' and <= '3' ? (type[5] == '2' ? ".xy" : ".xyz") : type is "float" or "float1" or "int" or "uint" ? ".x" : "";
				flare.Parameters.Add( (parameter, constants?.ExternalValues.FirstOrDefault( v => v.Name == parameter )?.Default ?? new float[4]) );
			}
			if ( from is not null ) setup.AppendLine( $"\t{name} = ({type})({from});" );
		}
		bool second = signature.Contains( "o1" );
		flare.Text = Frame.Replace( "@GAME@", fs.Profile.Title ).Replace( "@NAME@", asset[(asset.LastIndexOf( '/' ) + 1)..] ).Replace( "@DECLARED@", declared.ToString() ).Replace( "@BODY@", signature + body ).Replace( "@SETUP@", setup.ToString() )
			.Replace( "@CALL@", second ? "float4 more; FlareMain( position, where, light, more );" : "FlareMain( position, where, light );" );
		return flare;
	}

	// Ours: where the picture goes. The curves are the game's, each a x^3 + b x^2 + c x + d: over how much of the light is hidden
	// (0 none, 1 all) and over how far it stands from the middle of the screen (0 there, 1 at the edge).
	const string Frame = """
// HEADER: Description = "@GAME@ @NAME@";
#include "sbox/pass.slangh"

Mode( Default );
Mode( Forward );

#include "sbox/post/shared.slangh"

struct VertexInput
{
	float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
	float2 vTexCoord : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct PixelInput
{
	nointerpolation float4 vPlace : TEXCOORD0;    // its middle, and from there to its edges, in shares of the screen
	nointerpolation float2 vFlare : TEXCOORD1;    // opacity; how far the light is from the middle of the screen
	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } }
};

#include "sbox/classes/depth.slangh"

float4 FlareLight < Attribute( "FlareLight" ); >;             // where the light is on the screen (0..1), width by height of it, how large the spot is that can be hidden (heights)
float4 FlareShape < Attribute( "FlareShape" ); >;             // size, size, place along the line from the light through the middle (1 is the middle), opacity
float FlareFar < Attribute( "FlareFar" ); Default( 0.0f ); >; // how far off the light is, as the depth buffer counts it; 0 for the sun, behind everything
float4 FlareSizeHidden < Attribute( "FlareSizeHidden" ); >;
float4 FlareSizeAway < Attribute( "FlareSizeAway" ); >;
float4 FlareAlphaHidden < Attribute( "FlareAlphaHidden" ); >;
float4 FlareAlphaAway < Attribute( "FlareAlphaAway" ); >;

float FlareCurve( float4 c, float x ) { return ( ( c.x * x + c.y ) * x + c.z ) * x + c.w; }

bool Free( float2 pixel )
{
	float depth = Depth::GetNormalized( pixel );
	return depth <= 0 || ( FlareFar > 0 && Depth::Linearize( depth, pixel ) >= FlareFar );
}

[shader( "vertex" )] PixelInput MainVs( VertexInput i )
{
	PixelInput o;
	o.vPositionPs = float4( i.vPositionOs.xy, 0.0f, 1.0f );
	float seen = 0;
	[loop]
	for ( int n = 0; n < 32; n++ )
	{
		// evenly over the spot (a sunflower's pattern); no depth there is the sky
		float angle = n * 2.39996f, out_ = sqrt( ( n + 0.5f ) / 32.0f ) * FlareLight.w;
		float2 at = FlareLight.xy + float2( cos( angle ) / FlareLight.z, sin( angle ) ) * out_;
		if ( all( at > 0 ) && all( at < 1 ) && Free( floor( at * g_vViewportSize ) + 0.5f ) ) seen += 1.0f / 32.0f;
	}
	float hidden = 1 - seen, away = saturate( length( FlareLight.xy * 2 - 1 ) );
	float size = max( FlareCurve( FlareSizeHidden, hidden ), 0 ) * max( FlareCurve( FlareSizeAway, away ), 0 );
	float alpha = saturate( FlareCurve( FlareAlphaHidden, hidden ) ) * saturate( FlareCurve( FlareAlphaAway, away ) ) * FlareShape.w;
	if ( seen <= 0 ) alpha = 0;
	o.vPlace = float4( lerp( FlareLight.xy, 0.5f, FlareShape.z ), FlareShape.xy * size * 0.5f * float2( 1 / FlareLight.z, 1 ) );
	o.vFlare = float2( alpha, away );
	return o;
}

#include "sbox/post/common.slangh"

RenderState( BlendEnable, true );
RenderState( SrcBlend, ONE );
RenderState( DstBlend, ONE );
RenderState( BlendOp, ADD );
RenderState( SrcBlendAlpha, ZERO );
RenderState( DstBlendAlpha, ONE );

float FlareScale < Attribute( "FlareScale" ); Default( 1.0f ); >;
float3 FlareSunlight < Attribute( "FlareSunlight" ); >;
@DECLARED@
// ---- the game's shader, written out from its bytecode ----
@BODY@
// ---- end of it ----

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	if ( i.vFlare.x <= 0 || any( i.vPlace.zw <= 0 ) ) discard;
	float2 uv = ( i.vPositionSs.xy / g_vViewportSize - i.vPlace.xy ) / i.vPlace.zw * 0.5f + 0.5f;
	if ( any( uv < 0 ) || any( uv > 1 ) ) discard;
@SETUP@
	float4 position = float4( i.vPositionSs.xy, 0, 1 ), where = float4( uv, i.vFlare.x, 1 ), light = 0;
	@CALL@
	return float4( max( light.rgb, 0 ), 0 );
}
""";
}
