// What a blow does to the picture of whoever takes it: red from the side it came from, more contrast in the red, less colour.
// HEADER: Description = "Catalyst blow on the screen";

// The numbers are the game's (Faith_HitEffect_Prefab and its three visual environments), and so is the picture of where on the screen it
// lies (fx_ve_screenmasks), read from the player's own copy. See CatalystStruck for how it comes and goes.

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
    float2 vTexCoord : TEXCOORD0;

	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } }
};

[shader( "vertex" )] PixelInput MainVs( VertexInput i )
{
    PixelInput o;
    o.vPositionPs = float4( i.vPositionOs.xy, 0.0f, 1.0f );
    o.vTexCoord = i.vTexCoord;
    return o;
}

#include "sbox/post/common.slangh"

Texture2D g_tColorBuffer < Attribute( "ColorBuffer" ); SrgbRead( true ); >;
Texture2D g_tScreenMasks < Attribute( "ScreenMasks" ); SrgbRead( false ); >;

// to the left and to the front, as whoever was struck sees it
float2 StruckFrom < Attribute( "StruckFrom" ); Default2( 0.0f, 1.0f ); >;
// how much of it there is at this moment, and 1 for one that nearly ends it
float Struck < Attribute( "Struck" ); Default( 0.0f ); >;
float Critical < Attribute( "Critical" ); Default( 0.0f ); >;
// 0 where there is no picture for it
float Masked < Attribute( "Masked" ); Default( 0.0f ); >;

float2 VignetteScale < Attribute( "VignetteScale" ); Default2( 0.35f, 0.7f ); >;
float VignetteExponent < Attribute( "VignetteExponent" ); Default( 0.05f ); >;
float VignetteOpacity < Attribute( "VignetteOpacity" ); Default( 0.5f ); >;
float3 VignetteColour < Attribute( "VignetteColour" ); Default3( 0.75f, 0.0f, 0.0f ); >;
float ContrastMore < Attribute( "ContrastMore" ); Default( 0.337f ); >;
float ColourLess < Attribute( "ColourLess" ); Default( 0.214f ); >;
float Exposure < Attribute( "Exposure" ); Default( 0.25f ); >;

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
    float2 uv = CalculateViewportUv( i.vPositionSs.xy );
    float4 frame = g_tColorBuffer.SampleLevel( g_sPointClamp, uv, 0 );
    float3 colour = max( frame.rgb, 0.0f ) * exp2( Exposure * Struck );

    // colour goes, all of it in the worst case, and the red gets harder
    float grey = dot( colour, float3( 0.2126f, 0.7152f, 0.0722f ) );
    float3 rich = 1.0f - lerp( ColourLess, 1.0f, Critical ) * Struck + float3( ContrastMore * Struck, 0, 0 );
    colour = max( lerp( grey, colour, rich ), 0.0f );
    colour.r = max( ( colour.r - 0.18f ) * ( 1.0f + ContrastMore * Struck ) + 0.18f, 0.0f );

    float edge = pow( max( length( ( uv - 0.5f ) * VignetteScale ), 1e-4f ), VignetteExponent );
    colour = lerp( colour, VignetteColour, saturate( edge * VignetteOpacity ) * Struck );

    // the side it came from
    float side = max( StruckFrom.x, 0.0f ) * ( 1.0f - uv.x ) + max( -StruckFrom.x, 0.0f ) * uv.x + max( StruckFrom.y, 0.0f ) * ( 1.0f - uv.y ) + max( -StruckFrom.y, 0.0f ) * uv.y;
    float mask = Masked > 0.5f ? g_tScreenMasks.SampleLevel( g_sBilinearClamp, uv, 0 ).z : saturate( length( ( uv - 0.5f ) * 2.0f ) );
    float on = saturate( pow( saturate( side * mask ), Critical > 0.5f ? 4.0f : 8.0f ) * Struck );
    colour = lerp( colour, float3( 1, 0, 0 ), on );

    return float4( colour, frame.a );
}
