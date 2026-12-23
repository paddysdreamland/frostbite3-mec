// Catalyst fog over everything opaque: aerial perspective + height fog.
// HEADER: Description = "Catalyst fog: physical aerial perspective and height fog";

// As in Catalyst, one pass fogs what is opaque; transparent surfaces fog themselves in their own (lifted) shaders, at
// their own distance, with the same maths: fog_common.slang, which says what is lifted and what is ours. The sky
// takes its height fog in sky.shader.
//
// This is a screen-filling mesh in the engine's overlay layer (the "overlay" attribute), not a post-process: that layer is
// the last thing drawn before the engine keeps the lit frame for the next frame's screen-space reflections. A
// post-process comes after that, so water reflected a city without fog (user report 2026-12-15).
// The hardware blends it: what is there x transmittance + in-scatter, for every sample of a pixel.

#include "sbox/pass.slangh"

Mode( Forward );

#include "sbox/features.slangh"
#include "sbox/system.slangh"
#include "sbox/shading.slangh"

struct VS_INPUT
{
	float4 vPositionOs : POSITION < Semantic( PosXyz ); >;
};

struct PS_INPUT
{
	float4 vPositionPs : SV_Position;
};

#if ( PROGRAM == VFX_PROGRAM_VS )
[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;
	o.vPositionPs = float4( i.vPositionOs.xy, 0.5f, 1 );   // the mesh is one triangle over the whole screen
	return o;
}
#endif

#if ( PROGRAM == VFX_PROGRAM_PS )
#include "sbox/classes/depth.slangh"
#include "fog_scene.slangh"

float CatalystFog_FogDebug < Attribute( "CatalystFog_FogDebug" ); Default( 0 ); >;   // CatalystLevel.FogDebugView

BoolAttribute( overlay, true );
BoolAttribute( NoZPrepass, true );
BoolAttribute( DoNotCastShadows, true );

RenderState( CullMode, NONE );
RenderState( DepthEnable, false );
RenderState( DepthWriteEnable, false );
RenderState( BlendEnable, true );
RenderState( SrcBlend, ONE );
RenderState( DstBlend, SRC_ALPHA );
RenderState( BlendOp, ADD );
RenderState( SrcBlendAlpha, ZERO );
RenderState( DstBlendAlpha, ONE );
RenderState( BlendOpAlpha, ADD );

[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0
{
	CatalystFogParams P = CatalystFog_Params();
	float2 pixel = floor( i.vPositionPs.xy - g_vViewportOffset ) + 0.5f;

	// Silhouette edges: a pixel's colour can be mostly a near surface while the depth read here is what lies behind it. Take
	// the nearest distance among the 3x3 neighbours: edge pixels get the near surface's fog; elsewhere a near surface's fog
	// spreads by one pixel at most. Direction stays this pixel's. No depth is the sky, which is not drawn yet.
	float3 toPoint = Depth::GetWorldPosition( pixel ) - g_vCameraPositionWs;
	bool bSurface = false;
	float distUnits = 1e30f;
	[unroll] for ( int dy = -1; dy <= 1; dy++ )
	[unroll] for ( int dx = -1; dx <= 1; dx++ )
	{
		float2 at = clamp( pixel + float2( dx, dy ), 0.5f, g_vViewportSize - 0.5f );
		if ( Depth::GetNormalized( at ) <= 0 ) continue;
		bSurface = true;
		distUnits = min( distUnits, length( Depth::GetWorldPosition( at ) - g_vCameraPositionWs ) );
	}
	if ( CatalystFog_FogDebug > 0 )
		return float4( bSurface ? frac( distUnits * P.MetresPerUnit / 10.0f ) : 0, bSurface ? 0 : 1, bSurface && distUnits * P.MetresPerUnit < 2.0f ? 1 : 0, 0 );
	if ( !bSurface || P.FogEnable <= 0 ) return float4( 0, 0, 0, 1 );

	float transmittance; float3 inscatter;
	CatalystFog_Point( P, g_vCameraPositionWs, normalize( toPoint ), distUnits, transmittance, inscatter );
	return float4( inscatter, transmittance );
}
#endif
