// HEADER: Description = "Catalyst physical sky: precomputed scattering driven by Mirror's Edge Catalyst's SkyComponentData";

// Catalyst's SkyType_Physical is engine code; this is the same model rebuilt from what Frostbite's people published about it
// (Atmosphere.cs says what and where), fed with the level's own values for the time of day. The scattering is worked out on
// the processor, for the camera's height and for where the sun and the moon stand now, into a strip over the angle between a
// view and straight up. Here that is looked up, and the phases - the only place the compass comes in - are put to it.

#include "sbox/pass.slangh"

Mode( Forward );

#include "sbox/features.slangh"
#include "sbox/system.slangh"
#include "sbox/shading.slangh"

static const float kPi = 3.141592f;

// ---- set by CatalystLevel ----
Texture2D g_tSkyStrip < Attribute( "SkyStrip" ); >;               // 256 wide; rows: of the sun by air, by dust; of the moon by air, by dust; what gets through from beyond the air
float g_flHorizonCos < Default( 0 ); >;                           // cosine of the horizon from up here: the middle of the strip
float g_flMieG < Default( 0.854 ); >;                             // MieG
float3 g_vRayleighFilter < Default3( 0.5, 0.5, 0.5 ); >;          // RayleighPolarization
float3 g_vMieFilter < Default3( 0, 0, 0 ); >;                     // MiePolarization
float g_flIntensity < Default( 1.2 ); >;                          // LuminanceScale
float g_flSunSize < Default( 0.004 ); >;                          // SunSize: angular radius, radians
float3 g_vSunDisc < Default3( 0, 0, 0 ); >;                       // the disc's radiance, before the air
float3 g_vSunDirection < Default3( 0, 0, 1 ); >;                  // towards the sun, s&box world space
float3 g_vSunColor < Default3( 0, 0, 0 ); >;                      // Light1
float3 g_vMoonDirection < Default3( 0, 0, 1 ); >;                 // Light2: the moon
float3 g_vMoonColor < Default3( 0, 0, 0 ); >;

// The stars and the moon (NightSky.cs), on a sphere that turns with the clock.
Texture2D g_tSkyStars < Attribute( "SkyStars" ); >;               // 16 x 16 cells of the folded sphere across, the stars of each down: where it stands, picture + size
Texture2D g_tStar < Attribute( "SkyStarPicture" ); SrgbRead( true ); >;
Texture2D g_tMoon < Attribute( "SkyMoonPicture" ); SrgbRead( true ); >;
SamplerState g_sNight < Filter( TRILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;
float g_flStarGrid < Default( 2 ); >;
float g_flStarWidth < Default( 32 ); >;                           // texels of one picture
float g_flMoonWidth < Default( 256 ); >;
float3 g_vStarTint < Default3( 0, 0, 0 ); >;
float3 g_vMoonTint < Default3( 0, 0, 0 ); >;
float3 g_vStarsX < Default3( 1, 0, 0 ); >;
float3 g_vStarsY < Default3( 0, 1, 0 ); >;
float3 g_vStarsZ < Default3( 0, 0, 1 ); >;
float3 g_vMoonAt < Default3( 0, 0, -1 ); >;
float3 g_vMoonRight < Default3( 1, 0, 0 ); >;                     // over the picture's width
float3 g_vMoonUp < Default3( 0, 1, 0 ); >;

// pixel: how much of the sky one covers, in radians
float3 Stars( float3 ray, float pixel )
{
	float3 d = float3( dot( ray, g_vStarsX ), dot( ray, g_vStarsY ), dot( ray, g_vStarsZ ) );
	float3 o = d / ( abs( d.x ) + abs( d.y ) + abs( d.z ) );
	float2 at = o.xz;
	if ( o.y < 0 ) at = float2( ( 1 - abs( o.z ) ) * ( o.x < 0 ? -1 : 1 ), ( 1 - abs( o.x ) ) * ( o.z < 0 ? -1 : 1 ) );
	int2 cell = clamp( (int2)( ( at + 1 ) * 8 ), 0, 15 );
	float3 sum = 0;
	[loop]
	for ( int i = 0; i < 8; i++ )
	{
		float4 star = g_tSkyStars.Load( int3( cell.y * 16 + cell.x, i, 0 ) );
		if ( star.w <= 0 ) break;
		float size = frac( star.w );
		float3 right = normalize( cross( float3( 0, 1, 0 ), star.xyz ) );
		float2 uv = float2( dot( d, right ), -dot( d, cross( star.xyz, right ) ) ) / size + 0.5f;
		if ( any( uv < 0 ) || any( uv > 1 ) || dot( d, star.xyz ) < 0 ) continue;
		float level = max( log2( g_flStarWidth * pixel / size ), 0 );
		float inset = 0.5f * exp2( level ) / g_flStarWidth;       // keep off the neighbouring picture
		uv = clamp( uv, inset, 1 - inset );
		float picture = floor( star.w );
		uv = ( uv + float2( picture % g_flStarGrid, floor( picture / g_flStarGrid ) ) ) / g_flStarGrid;
		sum += g_tStar.SampleLevel( g_sNight, uv, level ).rgb;
	}
	return sum * g_vStarTint;
}

float3 Moon( float3 ray, float pixel )
{
	float facing = dot( ray, g_vMoonAt );
	if ( facing <= 0 ) return 0;
	float2 uv = float2( dot( ray, g_vMoonRight ), -dot( ray, g_vMoonUp ) ) / facing + 0.5f;
	if ( any( uv < 0 ) || any( uv > 1 ) ) return 0;
	return g_tMoon.SampleLevel( g_sNight, uv, max( log2( g_flMoonWidth * pixel * length( g_vMoonRight ) ), 0 ) ).rgb * g_vMoonTint;
}

// The clouds (CloudLayers.cs): flat layers, found by direction alone; the lower one is the first.
Texture2D g_tCloud1 < Attribute( "SkyCloud1" ); SrgbRead( false ); >;
Texture2D g_tCloud2 < Attribute( "SkyCloud2" ); SrgbRead( false ); >;
Texture2D g_tCloudMask < Attribute( "SkyCloudMask" ); SrgbRead( false ); >;
SamplerState g_sCloud < Filter( ANISOTROPIC ); AddressU( WRAP ); AddressV( WRAP ); MaxAniso( 8 ); >;
float4 g_vCloudPlace1 < Default4( 1, 0, 0, 0 ); >;                // cosine and sine of its turn, repeats per altitude, opacity
float4 g_vCloudPlace2 < Default4( 1, 0, 0, 0 ); >;
float4 g_vCloudLook1 < Default4( 0, 0, 0, 0 ); >;                 // repeats of the picture a second it drifts, phase g
float4 g_vCloudLook2 < Default4( 0, 0, 0, 0 ); >;
float3 g_vCloudSun1 < Default3( 0, 0, 0 ); >;                     // what it gives back of each light, before the phase
float3 g_vCloudSun2 < Default3( 0, 0, 0 ); >;
float3 g_vCloudMoon1 < Default3( 0, 0, 0 ); >;
float3 g_vCloudMoon2 < Default3( 0, 0, 0 ); >;
float3 g_vCloudSky1 < Default3( 0, 0, 0 ); >;                     // and of the sky around it
float3 g_vCloudSky2 < Default3( 0, 0, 0 ); >;

float CloudPhase( float g, float mu ) { return ( 1 - g * g ) / pow( max( 1 + g * g - 2 * g * mu, 1e-3f ), 1.5f ); }

/// Colour and opacity of one layer. Frostbite's X is s&box's Y, its Z is X.
float4 Cloud( Texture2D picture, float3 ray, float4 place, float4 look, float3 sun, float3 moon, float3 around )
{
	float2 at = ray.yx / max( ray.z, 0.02f );
	float2 uv = float2( at.x * place.x + at.y * place.y, -at.x * place.y + at.y * place.x ) * place.z - float2( 0, frac( g_flTime * look.x ) );   // the way they go is measured: towards the picture's bottom
	float mask = g_tCloudMask.SampleLevel( g_sNight, float2( 0.5f, 1 - asin( saturate( ray.z ) ) * ( 2.0f / 3.14159265f ) ), 0 ).r;
	float alpha = saturate( picture.Sample( g_sCloud, uv ).r * mask * place.w );
	float3 light = sun * CloudPhase( look.y, dot( ray, normalize( g_vSunDirection ) ) ) + moon * CloudPhase( look.y, dot( ray, normalize( g_vMoonDirection ) ) ) + around;
	return float4( light, ray.z > 0 ? alpha : 0 );
}

// Finest at the horizon, where the colour changes most (Bruneton's mapping, as in the game).
float StripAt( float c )
{
	float h = g_flHorizonCos;
	return c > h ? 0.5f + 0.5f * pow( saturate( ( c - h ) / ( 1 - h ) ), 0.2f ) : 0.5f - 0.5f * pow( saturate( ( h - c ) / ( 1 + h ) ), 0.2f );
}

float3 Strip( float x, int row )
{
	x *= 255.0f; int a = min( (int)x, 254 );
	return lerp( g_tSkyStrip.Load( int3( a, row, 0 ) ).rgb, g_tSkyStrip.Load( int3( a + 1, row, 0 ) ).rgb, x - a );
}

struct VS_INPUT
{
	float4 vPositionOs : POSITION < Semantic( PosXyz ); >;
};

struct PS_INPUT
{
	float3 vPositionWs : TEXCOORD1;
	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } }
};

#define IS_SPRITECARD 1
#include "sbox/system.slangh"

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;
	float flSkyboxScale = g_flNearPlane + g_flFarPlane;
	float3 vPositionWs = g_vCameraPositionWs.xyz + i.vPositionOs.xyz * flSkyboxScale;
	o.vPositionPs = Position3WsToPs( vPositionWs );
	o.vPositionWs = vPositionWs;
	return o;
}

#include "sbox/lighting.slangh"
#include "sbox/volumetric_fog.slangh"
#include "sbox/classes/fog.slangh"
#include "sbox/shadow.slangh"
#include "fog_scene.slangh"

RenderState( CullMode, NONE );
RenderState( DepthWriteEnable, false );
RenderState( DepthEnable, true );
RenderState( DepthFunc, GREATER_EQUAL );

BoolAttribute( sky, true );

struct PS_OUTPUT
{
	float4 vColor0 : SV_Target0;
};

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	PS_OUTPUT o;
	float3 ray = normalize( i.vPositionWs - g_vCameraPositionWs );

	float x = StripAt( ray.z );
	float pixel = max( length( ddx( ray ) ), length( ddy( ray ) ) );
	float g = g_flMieG;
	float3 color = 0;
	[unroll]
	for ( int l = 0; l < 2; l++ )
	{
		float mu = dot( ray, normalize( l == 0 ? g_vSunDirection : g_vMoonDirection ) );
		// the phases of Catalyst's own fog shaders, so that the far city runs into the sky without a seam
		float3 phaseR = g_vRayleighFilter * ( 0.8f * ( 1.4f + 0.5f * mu ) );
		float3 phaseM = g_vMieFilter * ( 3.0f * ( 1.0f - g * g ) / ( 2.0f * ( 2.0f + g * g ) ) * ( 1.0f + mu * mu ) / pow( max( 1.0f + g * g - 2.0f * g * mu, 1e-4f ), 1.5f ) );
		color += ( Strip( x, l * 2 ) * phaseR + Strip( x, l * 2 + 1 ) * phaseM ) * ( l == 0 ? g_vSunColor : g_vMoonColor ) * g_flIntensity;
	}

	// the sun's disc, SunSize as its angular radius, gone where the ground begins
	float disc = smoothstep( cos( g_flSunSize * 1.15f ), cos( g_flSunSize ), dot( ray, normalize( g_vSunDirection ) ) );
	float3 beyond = Stars( ray, pixel ) + Moon( ray, pixel ) + g_vSunDisc * disc;
	color += beyond * Strip( x, 4 ) * saturate( ( ray.z - g_flHorizonCos ) * 50.0f + 0.5f );

	float4 cloud = Cloud( g_tCloud2, ray, g_vCloudPlace2, g_vCloudLook2, g_vCloudSun2, g_vCloudMoon2, g_vCloudSky2 );
	color = lerp( color, cloud.rgb, cloud.a );
	cloud = Cloud( g_tCloud1, ray, g_vCloudPlace1, g_vCloudLook1, g_vCloudSun1, g_vCloudMoon1, g_vCloudSky1 );
	color = lerp( color, cloud.rgb, cloud.a );

	// the ground fog goes on past the last geometry and over the horizon; the aerial perspective is the sky itself
	color = CatalystFog_Sky( CatalystFog_Params(), color, ray, g_vCameraPositionWs, g_flFarPlane );

	o.vColor0 = float4( color, 1.0f );
	o.vColor0.rgb = Fog::ApplySky( i.vPositionWs, i.vPositionSs.xy, color );
	return o;
}
