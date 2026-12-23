// HEADER: Description = "Catalyst fallback: a checker until a surface's own shader is ready, with the game's default normal and RSM";

// What every surface wears while Catalyst's own shader for it is lifted and compiled on this machine, and everywhere with
// lifting off (user's call, 2026-12-19: before, each stand-in showed its material's diffuse, and the split building parts,
// whose textures are arrays, showed nothing at all and drew black). Written for the mount; none of the game's shader code.
//   Checker  the user's texture (FallbackTexture.cs), a plain 8-bit texture: decoded from sRGB here
//   Normal   _corepbr/textures/t_default_n (flat): tangent-space XY in R*A and G, Z rebuilt
//   RSM      _corepbr/textures/t_default_rsm: R reflectance 0.5 (unused here), G smoothness 0.25, B metalness 0
// Each comes with a flag; one that could not be made leaves a mid grey, a flat normal or a matte surface.

#include "sbox/pass.slangh"

#include "sbox/common_features.slangh"

Mode( Forward );
Mode( Depth, S_MODE_DEPTH );
Mode( ToolsShadingComplexity, "tools_shading_complexity.shader" );

#include "sbox/shared.slangh"

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
	float4 vColor : COLOR0 < Semantic( Color ); >;
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
};

#if ( PROGRAM == VFX_PROGRAM_VS )
#include "sbox/vertex.slangh"
#include "lightmap.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput v )
{
	PixelInput i = ProcessVertex( v );
	float4 tint = i.vVertexColor;
	CatalystLightmap_Vertex( v.vColor, tint, i.vVertexColor, i.vLightmapUV );
	return FinalizeVertex( i );
}
#endif

#if ( PROGRAM == VFX_PROGRAM_PS )
StaticCombo( S_RENDER_BACKFACES, F_RENDER_BACKFACES, Sys( ALL ) );

CreateInputTexture2D( Checker, Linear, 8, "None", "_color", "Material", Default4( 0.5, 0.5, 0.5, 1 ) );
CreateInputTexture2D( Normal, Linear, 8, "None", "_normal", "Material", Default4( 0.5, 0.5, 1, 1 ) );
CreateInputTexture2D( RSM, Linear, 8, "None", "_rsm", "Material", Default4( 0.5, 0.25, 0, 1 ) );
Texture2D g_tChecker < Channel( RGBA, Box( Checker ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
Texture2D g_tNormal < Channel( RGBA, Box( Normal ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
Texture2D g_tRsm < Channel( RGBA, Box( RSM ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
TextureAttribute( RepresentativeTexture, g_tChecker );
TextureAttribute( LightSim_DiffuseAlbedoTexture, g_tChecker );
BoolAttribute( renderbackfaces, F_RENDER_BACKFACES != 0 );

float g_flHasChecker < Default( 0 ); >;
float g_flHasNormal < Default( 0 ); >;
float g_flHasRsm < Default( 0 ); >;

#include "lightmap.slangh"
#include "sbox/pixel.slangh"

SamplerState g_sWrap < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); MaxAniso( 8 ); >;

// the sRGB curve: the checker is stored as the PNG has it
float3 FromSrgb( float3 c )
{
	return lerp( pow( ( c + 0.055 ) / 1.055, 2.4 ), c / 12.92, step( c, 0.04045 ) );
}

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	CatalystLightmap_Begin( i.vLightmapUV, i.vNormalWs );
	Material m = Material::Init( i );
	float2 uv = i.vTextureCoords.xy;

	// Sample everything, then select: no texture reads inside divergent branches.
	float4 checker = g_tChecker.Sample( g_sWrap, uv );
	float4 packedNormal = g_tNormal.Sample( g_sWrap, uv );
	float4 rsm = g_tRsm.Sample( g_sWrap, uv );

	m.Albedo = lerp( float3( 0.214, 0.214, 0.214 ), FromSrgb( checker.rgb ), g_flHasChecker );
	m.Opacity = 1.0;

	float2 xy = float2( packedNormal.r * packedNormal.a, packedNormal.g ) * 2.0 - 1.0;
	float3 normalTs = float3( xy, sqrt( saturate( 1.0 - dot( xy, xy ) ) ) );
	normalTs = lerp( float3( 0, 0, 1 ), normalTs, g_flHasNormal );
	m.Normal = TransformNormal( normalTs, i.vNormalWs, i.vTangentUWs, i.vTangentVWs );

	m.Roughness = lerp( 0.75, 1.0 - rsm.g, g_flHasRsm );
	m.Metalness = lerp( 0.0, rsm.b, g_flHasRsm );
	m.AmbientOcclusion = 1.0;
	m.Transmission = 0.0;
	m.TextureCoords = uv;

	return ShadingModelStandard::Shade( i, m );
}
#endif
