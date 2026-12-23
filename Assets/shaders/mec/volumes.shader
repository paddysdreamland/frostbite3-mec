// HEADER: Description = "Catalyst's balls of lit haze";

// Each is thickest in its middle and thins out to its edge as (1 - r / R) to the power of an exponent, and glows by itself. What the eye gets of it is the
// sum of that along the ray, as far as there is nothing solid in the way, in shares of R: the game's own measure (its SimpleVolumetrics shader).
// The game looks the sum up in a table; for the exponents 2 and 1, which nearly all of them have, it can be written down, and that is done here.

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
#include "sbox/classes/depth.slangh"

RenderState( BlendEnable, true );
RenderState( SrcBlend, ONE );
RenderState( DstBlend, ONE );
RenderState( BlendOp, ADD );
RenderState( SrcBlendAlpha, ZERO );
RenderState( DstBlendAlpha, ONE );

// two for each: middle as seen from the eye and radius; colour and exponent
StructuredBuffer<float4> HazeBalls < Attribute( "HazeBalls" ); >;
int HazeCount < Attribute( "HazeCount" ); Default( 0 ); >;

// The sum from the nearest point of the ray to the middle on to x, all in shares of the radius; b2 is how near that is, squared.
float Squared( float x, float b2 ) { float r = sqrt( x * x + b2 ); return x * ( 1 + b2 ) + x * x * x / 3 - x * r - b2 * log( max( x + r, 1e-7f ) ); }
float Plain( float x, float b2 ) { float r = sqrt( x * x + b2 ); return x - 0.5f * ( x * r + b2 * log( max( x + r, 1e-7f ) ) ); }

// for any other exponent: eight places (Gauss and Legendre's) on either side of the middle
float Summed( float from, float to, float b2, float exponent )
{
	static const float2 places[4] = { float2( 0.1834346f, 0.3626838f ), float2( 0.5255324f, 0.3137066f ), float2( 0.7966665f, 0.2223810f ), float2( 0.9602899f, 0.1012285f ) };
	float middle = ( from + to ) * 0.5f, half_ = ( to - from ) * 0.5f, sum = 0;
	[unroll] for ( int i = 0; i < 4; i++ )
	{
		float a = middle - half_ * places[i].x, b = middle + half_ * places[i].x;
		sum += places[i].y * ( pow( max( 1 - sqrt( a * a + b2 ), 1e-6f ), exponent ) + pow( max( 1 - sqrt( b * b + b2 ), 1e-6f ), exponent ) );
	}
	return sum * half_;
}

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	float2 pixel = floor( i.vPositionSs.xy - g_vViewportOffset ) + 0.5f;
	float3 to = Depth::GetWorldPosition( pixel ) - g_vCameraPositionWs;
	float solid = Depth::GetNormalized( pixel ) <= 0 ? 1e30f : length( to );
	float3 ray = normalize( to ), light = 0;

	[loop] for ( int n = 0; n < HazeCount; n++ )
	{
		float4 ball = HazeBalls[n * 2];
		float nearest = dot( ray, ball.xyz ), off = dot( ball.xyz, ball.xyz ) - nearest * nearest, deep = ball.w * ball.w - off;
		if ( deep <= 0 ) continue;
		deep = sqrt( deep );
		float from = max( nearest - deep, 0 ), till = min( nearest + deep, solid );
		if ( till <= from ) continue;
		float4 glow = HazeBalls[n * 2 + 1];
		float x0 = ( from - nearest ) / ball.w, x1 = ( till - nearest ) / ball.w, b2 = max( off, 0 ) / ( ball.w * ball.w ), thick;
		if ( abs( glow.w - 2 ) < 0.001f ) thick = Squared( x1, b2 ) - Squared( x0, b2 );
		else if ( abs( glow.w - 1 ) < 0.001f ) thick = Plain( x1, b2 ) - Plain( x0, b2 );
		else thick = x0 < 0 && x1 > 0 ? Summed( x0, 0, b2, glow.w ) + Summed( 0, x1, b2, glow.w ) : Summed( x0, x1, b2, glow.w );
		light += glow.rgb * max( thick, 0 );
	}
	return float4( light, 0 );
}
