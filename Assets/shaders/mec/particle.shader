// HEADER: Description = "Catalyst particles: dust, smoke, splinters";

// For the mount's effects (CatalystEffects). Ours: the maths follow from what the game's emitter settings are called and what
// they are set to; it contains none of the game's shader code.
//   a picture out of a sheet of them, fading over into the next one
//   alpha = ((alpha of the picture - min) / (max - min)) ^ exponent x opacity: with a growing exponent smoke wears away from its edges
//   light = every light with wrap-around, on normals that bulge towards the viewer, plus the ambient light
// Laid over what is behind it, or added to it where it glows by itself; fogged like the lifted transparent surfaces.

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
#include "fog_scene.slangh"

Texture2D g_tPicture < Attribute( "ParticlePicture" ); SrgbRead( true ); >;
SamplerState g_sPicture < Filter( TRILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

float g_flParticleUnit < Attribute( "ParticleUnit" ); Default( 1.0f ); >;    // what a light of 1 in the game is in this frame

BoolAttribute( translucent, true );
BoolAttribute( NoZPrepass, true );
BoolAttribute( DoNotCastShadows, true );

RenderState( CullMode, NONE );
RenderState( DepthWriteEnable, false );
RenderState( BlendEnable, true );
RenderState( SrcBlend, ONE );
RenderState( DstBlend, INV_SRC_ALPHA );
RenderState( BlendOp, ADD );
RenderState( SrcBlendAlpha, ZERO );
RenderState( DstBlendAlpha, ONE );
RenderState( BlendOpAlpha, ADD );

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	float4 picture = lerp( g_tPicture.Sample( g_sPicture, i.vPicture.xy ), g_tPicture.Sample( g_sPicture, i.vPicture.zw ), i.vMore.x );
	float alpha = saturate( ( picture.a - i.vMore.z ) / max( i.vMore.w - i.vMore.z, 0.001f ) );
	alpha = pow( alpha, i.vMore.y ) * i.vTint.a;
	// soft where it meets something solid
	if ( i.vLight.w > 0.0f ) alpha *= saturate( ( Depth::GetLinear( i.vPositionSs.xy ) - Depth::Linearize( Depth::Normalize( i.vPositionSs.z ) ) ) * i.vLight.w );
	if ( alpha < 0.002f ) discard;

	float3 vAt = i.vPositionWithOffsetWs.xyz + g_vHighPrecisionLightingOffsetWs.xyz;
	float3 vNormal = normalize( i.vNormalWs );
	float3 colour = picture.rgb * i.vTint.rgb;

	float3 light = AmbientLight::From( vAt, i.vPositionSs, vNormal );
	uint nLights = Light::CountAll( i.vPositionSs );
	for ( uint n = 0; n < nLights; n++ )
	{
		Light l = Light::From( vAt, i.vPositionSs, n, 0.0f, vNormal );
		light += l.Color * ( l.Attenuation * l.Visibility * saturate( ( dot( vNormal, l.Direction ) + i.vLight.y ) / ( 1.0f + i.vLight.y ) ) );
	}

	bool bGlows = i.vLight.z > 0.5f;
	// what glows is exposed with the rest, or as far as it is told to be steady it is as bright as it is whatever the exposure
	float steady = saturate( i.vLight.z - 1.0f ), exposure = g_flToneMapScalarLinear > 0.0f ? g_flToneMapScalarLinear : 1.0f;
	colour *= bGlows ? i.vLight.x * lerp( g_flParticleUnit, rcp( exposure ), steady ) : light * i.vLight.x;

	CatalystFogParams P = CatalystFog_Params();
	float3 vTo = vAt - g_vCameraPositionWs;
	float transmittance; float3 inscatter;
	CatalystFog_Point( P, g_vCameraPositionWs, normalize( vTo ), length( vTo ), transmittance, inscatter );
	colour = colour * transmittance + ( bGlows ? 0.0f : inscatter );

	// what glows is added to what is there, the rest lies over it
	return float4( colour * alpha, bGlows ? 0.0f : alpha );
}
#endif
