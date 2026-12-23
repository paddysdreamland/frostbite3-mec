// capture_cs: puts captured faces into a cube and blurs it for rougher surfaces (our own code; no game shader code).
// HEADER: DevShader = true;
// HEADER: Description = "Catalyst mount: reflection capture, cube assembly and roughness mips";
//
// s&box's own filter sets alpha to 1 everywhere, and Catalyst's local volumes need it: it says where they saw nothing.

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

Texture2D Slice < Attribute( "Slice" ); >;
TextureCube<float4> Work < Attribute( "Work" ); >;
RWTexture2DArray<float4> Output < Attribute( "Output" ); >;
SamplerState Linear < Filter( BILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

int Pass < Attribute( "Pass" ); Default( 0 ); >;       // 0: one face in, 1: one mip of all six out
int Face < Attribute( "Face" ); Default( 0 ); >;
int Size < Attribute( "Size" ); Default( 128 ); >;     // of the mip written
float Level < Attribute( "Level" ); Default( 0 ); >;   // its number
float3 FaceRight < Attribute( "FaceRight" ); >;        // the capture camera's axes, in the cube's space
float3 FaceUp < Attribute( "FaceUp" ); >;

// The direction through a texel of a cube face, as cube lookups have it
float3 Direction( uint2 texel, uint face )
{
	float2 uv = ( float2( texel ) * 2 + 1 ) / Size - 1;
	uv.y = -uv.y;
	if ( face == 0 ) return float3( 1, uv.y, -uv.x );
	if ( face == 1 ) return float3( -1, uv.y, uv.x );
	if ( face == 2 ) return float3( uv.x, 1, -uv.y );
	if ( face == 3 ) return float3( uv.x, -1, uv.y );
	if ( face == 4 ) return float3( uv.x, uv.y, 1 );
	return float3( -uv.x, uv.y, -1 );
}

float4 Blur( float3 normal )
{
	// the engine reads level 7 x sqrt( roughness ), and its GGX takes roughness squared
	float a = pow( Level / 7.0, 4.0 );
	float3 up = abs( normal.z ) < 0.9 ? float3( 0, 0, 1 ) : float3( 1, 0, 0 );
	float3 x = normalize( cross( up, normal ) ), y = cross( normal, x );
	float4 sum = 0; float weight = 0;
	const uint count = 128;
	for ( uint i = 0; i < count; i++ )
	{
		float2 xi = float2( ( i + 0.5 ) / count, reversebits( i ) * 2.3283064365386963e-10 );
		float cosTheta = sqrt( ( 1 - xi.x ) / ( 1 + ( a * a - 1 ) * xi.x ) ), sinTheta = sqrt( max( 1 - cosTheta * cosTheta, 0 ) ), phi = 6.2831853 * xi.y;
		float3 h = x * ( sinTheta * cos( phi ) ) + y * ( sinTheta * sin( phi ) ) + normal * cosTheta;
		float3 l = 2 * dot( normal, h ) * h - normal;
		float w = dot( normal, l );
		if ( w <= 0 ) continue;
		float4 c = Work.SampleLevel( Linear, l, 0 );
		sum += float4( sqrt( c.rgb ), c.a ) * w;   // averaged in a gentler curve, so one lit window does not become a blotch
		weight += w;
	}
	sum /= max( weight, 1e-5 );
	return float4( sum.rgb * sum.rgb, sum.a );
}

[numthreads( 8, 8, 1 )]
[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
{
	if ( any( id.xy >= (uint2)Size ) ) return;
	if ( Pass == 0 )
	{
		float3 d = Direction( id.xy, (uint)Face );
		float2 at = float2( dot( d, FaceRight ), -dot( d, FaceUp ) ) * 0.5 + 0.5;
		Output[uint3( id.xy, Face )] = Slice.Load( int3( clamp( int2( at * Size ), 0, Size - 1 ), 0 ) );
		return;
	}
	float3 n = normalize( Direction( id.xy, id.z ) );
	Output[id] = Level < 0.5 ? Work.SampleLevel( Linear, n, 0 ) : Blur( n );
}
