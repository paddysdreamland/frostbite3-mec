// HEADER: Description = "Catalyst drops and heat: what bends the picture behind it";

// For the mount's effects (CatalystEffects): the game draws these into a picture of their own by which it then shifts the whole frame. Here each
// shifts what is behind itself. The normal picture says which way, the alpha of the other one how much. Ours; none of the game's code.

#include "sbox/pass.slangh"

Mode( Forward );

#include "sbox/common_features.slangh"
#define S_TRANSLUCENT 1
#include "sbox/shared.slangh"

struct VertexInput
{
	float3 vPositionWs : POSITION < Semantic( PosXyz ); >;
	float4 vColor : COLOR0 < Semantic( Color ); >;
	float3 vNormalWs : NORMAL < Semantic( Normal ); >;
	float4 vPicture : TEXCOORD0 < Semantic( LowPrecisionUv ); >;      // in this frame and in the next
	float4 vMore : TEXCOORD1 < Semantic( LowPrecisionUv1 ); >;        // how far into the next, exponent, min, max
	float4 vLight : TANGENT < Semantic( TangentU_SignV ); >;          // how bright, wrap-around, glows by itself, one over how far it fades before something solid
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
	float4 vTint : TEXCOORD9;
	float4 vPicture : TEXCOORD10;
	float4 vMore : TEXCOORD11;
	float4 vLight : TEXCOORD12;
};

#if ( PROGRAM == VFX_PROGRAM_VS )

[shader( "vertex" )] PixelInput MainVs( VertexInput v )
{
	PixelInput i = (PixelInput)0;
	i.vPositionWs = v.vPositionWs - g_vHighPrecisionLightingOffsetWs.xyz;
	i.vPositionPs = Position3WsToPs( v.vPositionWs );
	i.vNormalWs = v.vNormalWs;
	i.vTint = v.vColor;
	i.vPicture = v.vPicture;
	i.vMore = v.vMore;
	i.vLight = v.vLight;
	return i;
}
#endif

#if ( PROGRAM == VFX_PROGRAM_PS )
#include "sbox/pixel.slangh"

Texture2D g_tPicture < Attribute( "ParticlePicture" ); SrgbRead( true ); >;
Texture2D g_tNormals < Attribute( "ParticleNormals" ); SrgbRead( false ); >;
Texture2D g_tBehind < Attribute( "ParticleBehind" ); SrgbRead( false ); >;
SamplerState g_sPicture < Filter( TRILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

float g_flBends < Attribute( "ParticleBends" ); Default( 20.0f ); >;    // pixels at most, on a screen 1080 high

BoolAttribute( translucent, true );
BoolAttribute( NoZPrepass, true );
BoolAttribute( DoNotCastShadows, true );

RenderState( CullMode, NONE );
RenderState( DepthWriteEnable, false );
RenderState( BlendEnable, true );
RenderState( SrcBlend, ONE );
RenderState( DstBlend, ZERO );
RenderState( BlendOp, ADD );
RenderState( SrcBlendAlpha, ZERO );
RenderState( DstBlendAlpha, ONE );
RenderState( BlendOpAlpha, ADD );

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	float4 picture = lerp( g_tPicture.Sample( g_sPicture, i.vPicture.xy ), g_tPicture.Sample( g_sPicture, i.vPicture.zw ), i.vMore.x );
	float alpha = saturate( ( picture.a - i.vMore.z ) / max( i.vMore.w - i.vMore.z, 0.001f ) );
	alpha = pow( alpha, i.vMore.y ) * i.vTint.a;
	if ( i.vLight.w > 0.0f ) alpha *= saturate( ( Depth::GetLinear( i.vPositionSs.xy ) - Depth::Linearize( Depth::Normalize( i.vPositionSs.z ) ) ) * i.vLight.w );
	if ( alpha < 0.004f ) discard;

	// x and y lie in red and alpha of these, as in all of the game's normal pictures
	float4 packed = lerp( g_tNormals.Sample( g_sPicture, i.vPicture.xy ), g_tNormals.Sample( g_sPicture, i.vPicture.zw ), i.vMore.x );
	float2 bend = ( packed.xw * 2.0f - 1.0f ) * g_flBends * alpha * g_vViewportSize.y / 1080.0f;
	float2 uv = ( i.vPositionSs.xy + float2( bend.x, -bend.y ) ) * g_vInvViewportSize.xy * g_vFrameBufferCopyInvSizeAndUvScale.zw;
	return float4( g_tBehind.SampleLevel( g_sBilinearMirror, uv, 0 ).rgb, 1.0f );
}
#endif
