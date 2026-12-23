// HEADER: Description = "Catalyst picture: an image as it is, unlit - the cards the controllers' spawn icons are rendered from";

// A picture on a card (CatalystSpawnIcon.cs, SpawnIconLoader): the page's own pixels, neither lit nor shaded, opaque, both sides.
// Written for the mount; none of the game's shader code.
//   Picture  a plain 8-bit texture made from the page (Bitmap.ToTexture), so it holds the sRGB values: decoded here,
//            and encoded again where the picture is written out

#include "sbox/pass.slangh"

#include "sbox/common_features.slangh"

Mode( Forward );

#include "sbox/shared.slangh"

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
};

#if ( PROGRAM == VFX_PROGRAM_VS )
#include "sbox/vertex.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput v )
{
	PixelInput i = ProcessVertex( v );
	return FinalizeVertex( i );
}
#endif

#if ( PROGRAM == VFX_PROGRAM_PS )
RenderState( CullMode, NONE );

CreateInputTexture2D( Picture, Linear, 8, "None", "_color", "Material", Default4( 0.5, 0.5, 0.5, 1 ) );
Texture2D g_tPicture < Channel( RGBA, Box( Picture ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
TextureAttribute( RepresentativeTexture, g_tPicture );

SamplerState g_sPicture < Filter( TRILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

// the sRGB curve: the picture is stored as the page has it
float3 FromSrgb( float3 c )
{
	return lerp( pow( ( c + 0.055 ) / 1.055, 2.4 ), c / 12.92, step( c, 0.04045 ) );
}

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	float4 c = g_tPicture.Sample( g_sPicture, i.vTextureCoords.xy );
	return float4( FromSrgb( c.rgb ), 1.0 );
}
#endif
