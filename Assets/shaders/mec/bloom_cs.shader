// bloom_cs: the game's bloom, five Gaussians of the frame that widen sideways only.
// HEADER: DevShader = true;
// HEADER: Description = "Catalyst mount: horizontal bloom pyramid";
//
// Our own code, after what the game's engine does with the same numbers (its GaussianPyramid and CombineTextures passes): each
// level is half as wide as the one before it and blurred with a Gaussian of two texels, never brighter than GaussianClamp, and
// the five are added up by weight and colour. BloomDirection_Horizontal halves and blurs the width alone, which is what draws
// bright things out into streaks. Where the pyramid starts is not in the data: a quarter of the frame, and the first level
// soft both ways, are ours, measured on the streaks in a picture of the game.

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/post/shared.slangh"

// 0: quarter size, exposed; 1: half as wide; 2: half as high; 3: the sum of the five
DynamicCombo( D_PASS, 0..3, Sys( ALL ) );

SamplerState Bilinear < Filter( BILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

Texture2D BloomSource < Attribute( "BloomSource" ); >;
Texture2D BloomLevel1 < Attribute( "BloomLevel1" ); >;
Texture2D BloomLevel2 < Attribute( "BloomLevel2" ); >;
Texture2D BloomLevel3 < Attribute( "BloomLevel3" ); >;
Texture2D BloomLevel4 < Attribute( "BloomLevel4" ); >;
Texture2D BloomLevel5 < Attribute( "BloomLevel5" ); >;
RWTexture2D<float4> BloomTarget < Attribute( "BloomTarget" ); >;

float BloomClamp < Attribute( "BloomClamp" ); Default( 65504.0f ); >;
float3 BloomWeight1 < Attribute( "BloomWeight1" ); >;
float3 BloomWeight2 < Attribute( "BloomWeight2" ); >;
float3 BloomWeight3 < Attribute( "BloomWeight3" ); >;
float3 BloomWeight4 < Attribute( "BloomWeight4" ); >;
float3 BloomWeight5 < Attribute( "BloomWeight5" ); >;

float3 Bound( float3 c ) { return min( max( c, 0.0f ), BloomClamp ); }

[numthreads( 8, 8, 1 )]
[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
{
	uint2 size, from;
	BloomTarget.GetDimensions( size.x, size.y );
	if ( any( id.xy >= size ) ) return;
	BloomSource.GetDimensions( from.x, from.y );
	float2 uv = ( float2( id.xy ) + 0.5f ) / float2( size );
	float3 sum = 0.0f;

#if D_PASS == 0
	float exposure = g_flToneMapScalarLinear > 0.0f ? g_flToneMapScalarLinear : 1.0f;
	float2 texel = 1.0f / float2( from );
	sum += Bound( BloomSource.SampleLevel( Bilinear, uv + texel * float2( -1, -1 ), 0 ).rgb * exposure );
	sum += Bound( BloomSource.SampleLevel( Bilinear, uv + texel * float2(  1, -1 ), 0 ).rgb * exposure );
	sum += Bound( BloomSource.SampleLevel( Bilinear, uv + texel * float2( -1,  1 ), 0 ).rgb * exposure );
	sum += Bound( BloomSource.SampleLevel( Bilinear, uv + texel * float2(  1,  1 ), 0 ).rgb * exposure );
	sum *= 0.25f;
#elif D_PASS == 3
	sum += BloomLevel1.SampleLevel( Bilinear, uv, 0 ).rgb * BloomWeight1;
	sum += BloomLevel2.SampleLevel( Bilinear, uv, 0 ).rgb * BloomWeight2;
	sum += BloomLevel3.SampleLevel( Bilinear, uv, 0 ).rgb * BloomWeight3;
	sum += BloomLevel4.SampleLevel( Bilinear, uv, 0 ).rgb * BloomWeight4;
	sum += BloomLevel5.SampleLevel( Bilinear, uv, 0 ).rgb * BloomWeight5;
#else
	// twelve texels around where this one lies in the larger picture
#if D_PASS == 1
	const int2 along = int2( 1, 0 );
#else
	const int2 along = int2( 0, 1 );
#endif
	float2 at = uv * float2( from );
	int2 last = int2( from ) - 1;
	float middle = dot( at, float2( along ) );
	int first = (int)floor( middle ) - 6;
	float total = 0.0f;
	for ( int i = 0; i < 13; i++ )
	{
		int k = first + i;
		float off = (float)k + 0.5f - middle;
		float weight = exp( -off * off * 0.125f );
		int2 texel = along * k + int2( floor( at ) ) * ( 1 - along );
		sum += Bound( BloomSource.Load( int3( clamp( texel, int2( 0, 0 ), last ), 0 ) ).rgb ) * weight;
		total += weight;
	}
	sum /= total;
#endif

	BloomTarget[id.xy] = float4( sum, 1.0f );
}
