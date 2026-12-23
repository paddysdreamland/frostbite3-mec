namespace Frostbite3.Base;

/// <summary>
/// The include files a lifted shader asks for, word for word as they are in Assets/shaders. A mount that comes packaged with the game has its
/// files mounted for the menu, where its own code cannot read them; from a project in the editor the files themselves are used. Made from
/// those files by Tools/includes.js: change them there, not here.
/// </summary>
static class ShaderIncludes
{
	public static string Of( string name ) => name switch { "mec/fog_common.slang" => File0, "mec/lightmap.slangh" => File1, _ => null };

	const string File0 = """
// Catalyst's fog for one point: aerial perspective and height fog, shared by
//   fog.shader             the post pass (imports this as a module), for opaque surfaces (Catalyst's engine fogs its deferred surfaces in a pass)
//   lifted shaders         transparent ones fog themselves at their own distance, as Catalyst's forward shaders do;
//                          the mount inlines this file into them (ShaderLift, LiftContext.CatalystFog)
// One copy of the maths, so a window and the wall behind it are fogged by the same rule.
// The same maths is ShaderIncludes.File0 (shaders the mount compiles at run time): change both. On 2026-12-18 only File0 had the
// game's fog band, and the sky's old march over a hard slab top made rings in the night sky.
//
// All of it is the mount's own code; none of the game's shader code is in it (2026-12-23: the composite was rewritten from the
// formulas, for publishing). What it follows:
//   the phases     Mie: Cornette & Shanks (1992); Rayleigh: the game's straight line in mu (its numbers, read from its forward
//                  shaders, SS_Generic_Glass_Shard vs permutation 10), with the polarisation tints and the game's 1.05 on Mie
//                  in front of the camera; neither phase carries 1 / (4 pi): the light tables hold in-scatter / (4 pi)
//   the mix        the usual fog model: colour x transmittance + in-scatter, the height-fog colour (horizon light x
//                  HeightFogColorMult + HeightFogColorAdd) blended in by (1 - height-fog transmittance), which never drops
//                  under MinHeightFogTransmittance (the game's values, its SkyComponentData / fog settings)
//   the scattering the aerial perspective: a short march with the sky's own tables, as Frostbite fills a small volume in front
//                  of the camera; the height-fog density: the game's band around HeightFogAltitude, from Depth / VisibilityRange

#ifndef CATALYST_FOG_COMMON
#define CATALYST_FOG_COMMON

struct CatalystFogParams
{
	float3 Rayleigh; float Mie; float MieG; float RayleighHeight; float MieHeight;
	float3 AirExtinction; float MieExtinction; float PlanetRadius; float AtmosphereRadius;
	float3 RayleighPolarization; float3 MiePolarization; float AerialPerspectiveScale; float FogStartDistance;
	float3 HeightFogColorMult; float3 HeightFogColorAdd; float MinHeightFogTransmittance;
	float3 SunDirection; float3 SunColor; float3 MoonDirection; float3 MoonColor;
	float3 HorizonSunRayleigh; float3 HorizonSunMie; float3 HorizonMoonRayleigh; float3 HorizonMoonMie;
	float HeightFogEnable; float HeightFogAltitude; float HeightFogDepth; float HeightFogVisibilityRange; float HeightFogSoftness;
	float FogEnable; float MetresPerUnit; float GroundAltitude;
};

/// Optical depth of the height fog along a ray of length dist (m): Catalyst's own, from its sky / fog pass (read by the MEC Cinematic
/// Tool). A band whose density is the slope of s(y) = 1 / (1 + 2^((y - A) 4 / D)): thickest at A (HeightFogAltitude), where 2 % of
/// the light gets through HeightFogVisibilityRange, 0.64 of that D / 2 away, 0.22 at D, nearly none at 2 D. Along a ray it adds up to
/// the difference of s at the ray's two ends, so it needs no march (steps and quadratic are no longer used).
float CatalystFog_SlabDepth( CatalystFogParams P, float camAlt, float dirZ, float dist, int steps, bool quadratic )
{
	float a = 4.0f / max( P.HeightFogDepth, 1.0f );
	float h = dirZ * dist;
	if ( abs( h ) < 0.01f ) h = h < 0.0f ? -0.01f : 0.01f;
	float s0 = 1.0f / ( 1.0f + exp2( ( camAlt - P.HeightFogAltitude ) * a ) );
	float s1 = 1.0f / ( 1.0f + exp2( ( camAlt + h - P.HeightFogAltitude ) * a ) );
	// the game's C.z: log2(50) / V of extinction a metre at the thickest, over the slope s has there (a ln 2 / 4)
	float cz = 5.643856f / max( P.HeightFogVisibilityRange, 1.0f ) * 5.770780f / a;
	return abs( dist * cz * ( s1 - s0 ) / h ) * 0.693147f;   // the game's is base 2 (T = 2^-x); this is the natural one
}

/// What scatters at a height: sunlight and moonlight as they get there through the air, and what arrives scattered already.
/// From the tables of the sky (Atmosphere.cs), for where the two lights stand now: a row each for what air and what dust
/// scatter, of the sun and of the moon, finest near the ground.
Texture2D CatalystFog_Light < Attribute( "CatalystFog_Light" ); >;

float3 CatalystFog_LightRow( float x, int row )
{
	int a = min( (int)x, 30 );
	return lerp( CatalystFog_Light.Load( int3( a, row, 0 ) ).rgb, CatalystFog_Light.Load( int3( a + 1, row, 0 ) ).rgb, x - a );
}

/// The light scattered along the view ray, of both lights, Y-up: the sky's own model, a march with its tables.
void CatalystFog_March( CatalystFogParams P, float3 view, float altitude, float rayLength,
	out float3 r0, out float3 m0, out float3 r1, out float3 m1, out float3 transmittance )
{
	r0 = 0; m0 = 0; r1 = 0; m1 = 0;
	float3 origin = float3( 0, P.PlanetRadius + max( altitude, 1.0f ), 0 );
	const int steps = 8;
	float stepLength = rayLength / steps;
	float mExt = P.Mie * P.MieExtinction;
	float odR = 0, odM = 0;
	[loop]
	for ( int i = 0; i < steps; i++ )
	{
		float3 p = origin + view * ( stepLength * ( i + 0.5f ) );
		float h = length( p ) - P.PlanetRadius;
		float dR = exp( min( -h / P.RayleighHeight, 60.0f ) ) * stepLength;
		float dM = exp( min( -h / P.MieHeight, 60.0f ) ) * stepLength;
		float3 seen = exp( -( P.AirExtinction * ( odR + dR * 0.5f ) + mExt * ( odM + dM * 0.5f ) ) );
		odR += dR; odM += dM;
		float x = sqrt( saturate( h / ( P.AtmosphereRadius - P.PlanetRadius ) ) ) * 31.0f;
		r0 += dR * seen * CatalystFog_LightRow( x, 0 ); m0 += dM * seen * CatalystFog_LightRow( x, 1 );
		r1 += dR * seen * CatalystFog_LightRow( x, 2 ); m1 += dM * seen * CatalystFog_LightRow( x, 3 );
	}
	r0 *= P.Rayleigh; r1 *= P.Rayleigh; m0 *= P.Mie; m1 *= P.Mie;
	transmittance = exp( -( P.AirExtinction * odR + mExt * odM ) );
}

/// Mie phase, Cornette & Shanks (1992): 3/2 (1 - g^2) / (2 + g^2) x (1 + mu^2) / (1 + g^2 - 2 g mu)^(3/2), without the 1 / (4 pi).
float CatalystFog_MiePhase( float mu, float g )
{
	float gg = g * g;
	float d = max( 1.0f + gg - 2.0f * g * mu, 1e-6f );
	return 1.5f * ( 1.0f - gg ) / ( 2.0f + gg ) * ( 1.0f + mu * mu ) / ( d * sqrt( d ) );
}

/// Rayleigh phase as Catalyst has it: 1.12 + 0.4 mu (the game's numbers), not the textbook 3/4 (1 + mu^2); without the 1 / (4 pi).
float CatalystFog_RayleighPhase( float mu ) { return 1.12f + 0.4f * mu; }

/// Light scattered toward the eye along dir, from the sun (rayleigh0 / mie0) and the moon (rayleigh1 / mie1): each light's colour x
/// (Rayleigh amount x phase x RayleighPolarization + Mie amount x phase x MiePolarization x mieGain), divided by 4 pi.
float3 CatalystFog_Lit( CatalystFogParams P, float3 dir, float3 rayleigh0, float3 mie0, float3 rayleigh1, float3 mie1, float mieGain )
{
	float3 sum = 0;
	[unroll]
	for ( int light = 0; light < 2; light++ )
	{
		float3 towards = normalize( light == 0 ? P.SunDirection : P.MoonDirection );
		float mu = clamp( dot( dir, towards ), -1.0f, 1.0f );
		float3 rayleigh = light == 0 ? rayleigh0 : rayleigh1, mie = light == 0 ? mie0 : mie1;
		float3 colour = light == 0 ? P.SunColor : P.MoonColor;
		sum += colour * ( rayleigh * CatalystFog_RayleighPhase( mu ) * P.RayleighPolarization + mie * ( CatalystFog_MiePhase( mu, P.MieG ) * mieGain ) * P.MiePolarization );
	}
	return sum / ( 4.0f * 3.14159265f );
}

/// The height fog's colour toward dir: the horizon's light (both lights) x HeightFogColorMult + HeightFogColorAdd.
float3 CatalystFog_HeightColour( CatalystFogParams P, float3 dir )
{
	return CatalystFog_Lit( P, dir, P.HorizonSunRayleigh, P.HorizonSunMie, P.HorizonMoonRayleigh, P.HorizonMoonMie, 1.0f ) * P.HeightFogColorMult + P.HeightFogColorAdd;
}

/// Fog for a surface point distUnits (s&box units) from the camera along dir: what its colour is multiplied by
/// (transmittance) and what is added (in-scatter). Fogged colour = colour x transmittance + in-scatter.
void CatalystFog_Point( CatalystFogParams P, float3 cameraWs, float3 dir, float distUnits, out float transmittance, out float3 inscatter )
{
	transmittance = 1; inscatter = 0;
	if ( P.FogEnable <= 0 ) return;
	float dist = max( 0.0f, distUnits * P.MetresPerUnit - P.FogStartDistance );
	float camAlt = cameraWs.z * P.MetresPerUnit + P.GroundAltitude;

	// aerial perspective (ours): in-scatter and transmittance from camera to point
	float3 apR0, apM0, apR1, apM1, apT;
	CatalystFog_March( P, dir.xzy, camAlt, dist * P.AerialPerspectiveScale, apR0, apM0, apR1, apM1, apT );

	// what the air in between scatters toward the eye (the game puts 1.05 on Mie here); the march is unnormalised, as the sky
	// uses it, so CatalystFog_Lit's 1 / (4 pi) is what keeps it from coming out ~12.6x too bright
	inscatter = CatalystFog_Lit( P, dir, apR0, apM0, apR1, apM1, 1.05f );

	// height fog: transmittance and colour mix as the game's sky / fog pass has them (a band around HeightFogAltitude).
	float heightT = P.HeightFogEnable > 0 ? max( P.MinHeightFogTransmittance, exp( -CatalystFog_SlabDepth( P, camAlt, dir.z, dist, 16, false ) ) ) : 1.0f;
	float fog = ( 1.0f - heightT ) * P.FogEnable;
	inscatter = lerp( inscatter, CatalystFog_HeightColour( P, dir ), fog );
	transmittance = dot( apT, 1.0f / 3.0f ) * heightT;
}

/// Height fog over the sky: the band along the view ray to the far plane, as the game's pass takes it (its maximum distance).
/// No aerial perspective: the sky draws its own atmosphere.
float3 CatalystFog_Sky( CatalystFogParams P, float3 sky, float3 dir, float3 cameraWs, float farUnits )
{
	if ( P.FogEnable <= 0 || P.HeightFogEnable <= 0 ) return sky;
	float camAlt = cameraWs.z * P.MetresPerUnit + P.GroundAltitude;
	float far = farUnits * P.MetresPerUnit;
	float heightT = max( P.MinHeightFogTransmittance, exp( -CatalystFog_SlabDepth( P, camAlt, dir.z, far, 32, true ) ) );
	return lerp( sky, CatalystFog_HeightColour( P, dir ), ( 1.0f - heightT ) * P.FogEnable );
}

#endif
""";

	const string File1 = """
// Catalyst's own indirect light in a surface shader: the light map the mount computes from the game's Enlighten data
// (CatalystEnlighten.cs) takes the place of s&box's flat ambient colour. Everything else in the shading is untouched.
// Our own code. Include it in the pixel stage before sbox/pixel.slangh, and call
//   CatalystLightmap_Vertex   at the end of the vertex shader
//   CatalystLightmap_Begin    first thing in the pixel shader
//
// An object's place in the light map travels in its tint, as a 24-bit number: a tint is per instance and keeps the object
// in the GPU-driven path, which a per-object attribute would not. The number picks a rectangle from a table texture.
// A vertex's place in that rectangle is packed into its colour (green, blue, alpha: 11 + 11 bits, then 2 bits naming the
// rectangle for objects that have several). Red stays what it was, the sub-material index.
//
// With the light comes the direction most of it arrives from, so that a normal map catches it. What the game did not bake
// (a dot of a rectangle) has one value for the whole object, and takes the mount's probe volume instead where that reaches
// (CatalystProbes.cs, through s&box's own indirect light volumes); baked surfaces leave the volume alone.
#ifndef CATALYST_LIGHTMAP_H
#define CATALYST_LIGHTMAP_H

#if ( PROGRAM == VFX_PROGRAM_VS )

Texture2D CatalystLightmap_Rects < Attribute( "CatalystLightmap_Rects" ); SrgbRead( false ); >;
float4 CatalystLightmap_Info < Attribute( "CatalystLightmap_Info" ); Default4( 0, 0, 0, 0 ); >;   // table width, 1 / atlas size, ids in use (0: off)

// The light map position of a vertex, or -1 where the object has none. An object that has one is not tinted: its tint is
// the number, so it goes back to white.
void CatalystLightmap_Vertex( float4 vPacked, inout float4 vTint, inout float4 vVertexColor, out float2 vUv )
{
	vUv = float2( -1, -1 );
	if ( CatalystLightmap_Info.w <= 0 )
		return;

	uint3 t = (uint3)round( saturate( vTint.rgb ) * 255.0 );
	uint id = ( t.r << 16 ) | ( t.g << 8 ) | t.b;
	if ( id == 0 || id >= (uint)CatalystLightmap_Info.w )
		return;

	uint3 c = (uint3)round( saturate( vPacked.gba ) * 255.0 );
	uint packed = c.r | ( c.g << 8 ) | ( c.b << 16 );
	id += packed >> 22;

	uint width = (uint)CatalystLightmap_Info.x;
	float4 rect = CatalystLightmap_Rects.Load( int3( id % width, id / width, 0 ) );
	if ( rect.z <= 0 )
		return;

	float2 at = float2( packed & 2047, ( packed >> 11 ) & 2047 ) / 2047.0;
	vUv = ( rect.xy + at * rect.zw ) * CatalystLightmap_Info.yz;
	if ( rect.z < 0.01 )
		vUv.x += 2;   // not baked: one value for the whole object
	vTint = float4( 1, 1, 1, vTint.a );
	vVertexColor = float4( 1, 1, 1, vVertexColor.a );
}

#endif

#if ( PROGRAM == VFX_PROGRAM_PS )

// what declares the names taken over below, so that only the lighting code that follows sees the new meaning
#include "sbox/view_environment.slangh"
#include "sbox/ddgi.slangh"
#include "sbox/classes/ambient_light.slangh"

Texture2D CatalystLightmap_Atlas < Attribute( "CatalystLightmap_Atlas" ); SrgbRead( false ); >;
Texture2D CatalystLightmap_Toward < Attribute( "CatalystLightmap_Toward" ); SrgbRead( false ); >;   // direction x 0.5 + 0.5, and how much of the light shares it
float CatalystLightmap_Detail < Attribute( "CatalystLightmap_Detail" ); Default( 1 ); >;   // how much normal maps catch of the direction
SamplerState CatalystLightmap_Sampler < Filter( BILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

static float4 s_vCatalystLight;        // irradiance / pi; a: 1 from the light map, else the engine's ambient
static float4 s_vCatalystToward;       // xyz unit direction, w focus
static float3 s_vCatalystSurface;      // the surface's own normal, before its normal map
static float s_flCatalystVolumes;      // 0 where the light map has the last word
static float s_flCatalystSky;          // how much of the environment a surface sees: what it gets of the open sky's light
static float3 s_vCatalystNormal;       // the shaded normal and the mirror direction, once the surface is known (else 0)
static float3 s_vCatalystMirror;

TextureCube CatalystReflections_Distant < Attribute( "CatalystReflections_Distant" ); >;   // the district's distant reflection volume
float CatalystReflections_On < Attribute( "CatalystReflections_On" ); Default( 0 ); >;

void CatalystLightmap_Begin( float2 vUv, float3 vNormalWs )
{
	s_vCatalystLight = AmbientLightColor;
	s_vCatalystToward = 0;
	s_vCatalystSurface = normalize( vNormalWs );
	s_flCatalystVolumes = 1;
	s_flCatalystSky = 1;
	s_vCatalystNormal = s_vCatalystMirror = 0;
	if ( vUv.x < 0 )
		return;

	bool bBaked = vUv.x < 1.5;
	if ( !bBaked )
		vUv.x -= 2;
	float3 vOpen = s_vCatalystLight.rgb;   // what a surface under the whole sky would get
	s_vCatalystLight = float4( CatalystLightmap_Atlas.SampleLevel( CatalystLightmap_Sampler, vUv, 0 ).rgb, 1 );
	s_flCatalystSky = saturate( dot( s_vCatalystLight.rgb, 1 ) / max( dot( vOpen, 1 ), 1e-6 ) );
	if ( !bBaked )
		return;

	s_flCatalystVolumes = 0;
	float4 toward = CatalystLightmap_Toward.SampleLevel( CatalystLightmap_Sampler, vUv, 0 );
	float3 d = toward.xyz * 2 - 1;
	s_vCatalystToward = float4( d * rsqrt( max( dot( d, d ), 1e-4 ) ), toward.w );
}

// The light for a normal. The map's value is for the surface itself, so where the normal map is flat the result is exactly
// that. The share that comes from one direction grows or shrinks by how far the mapped normal leans toward it: the
// difference of the two cosines, not their quotient, which under light skimming a floor made every faint bump swing it
// several times over and the floor as a whole too dark (user report 2026-12-15).
float4 CatalystLightmap_Ambient( float3 vNormalWs )
{
	float flFocus = s_vCatalystToward.w;
	if ( flFocus <= 0 )
		return s_vCatalystLight;
	float flLean = dot( vNormalWs - s_vCatalystSurface, s_vCatalystToward.xyz );
	float flOwn = max( dot( s_vCatalystSurface, s_vCatalystToward.xyz ), 0.4 );
	return float4( s_vCatalystLight.rgb * clamp( 1 + flFocus * CatalystLightmap_Detail * flLean / flOwn, 0.2, 2 ), s_vCatalystLight.a );
}

// The surface as it will be lit: call before the lighting.
void CatalystLightmap_Surface( float3 vPositionWs, float3 vNormalWs )
{
	s_vCatalystNormal = vNormalWs;
	s_vCatalystMirror = reflect( normalize( vPositionWs - g_vCameraPositionWs ), vNormalWs );
}

// A local reflection volume where it saw something, and behind it the district's distant one, dimmed by how much sky reaches
// the surface (UseSkyVisibilityAsAO). The distant one is looked up along the true mirror direction: the engine's own is bent
// toward the local box's walls.
float3 CatalystLightmap_Reflection( float3 vLocal, float flLevel, uint nProbe, TextureCube tCube )
{
	float4 vNear = SampleEnvMapLevel( vLocal, flLevel, tCube );
	float3 vResult = vNear.rgb * EnvMapColor( nProbe );
	if ( CatalystReflections_On > 0 && vNear.a < 1 )
	{
		float3 vFar = dot( s_vCatalystMirror, s_vCatalystMirror ) > 0
			? normalize( lerp( s_vCatalystMirror, s_vCatalystNormal, min( flLevel, 0.999 ) ) )
			: mul( (float3x3)EnvMapWorldToLocal( nProbe ), vLocal );
		vResult += ( 1 - vNear.a ) * s_flCatalystSky * CatalystReflections_Distant.SampleLevel( g_sTrilinearWrap, vFar, flLevel * 7 ).rgb;
	}
	return vResult;
}

// From here on the engine's lighting reads the light map wherever it would read the ambient colour, at its own normal,
// and its probe volumes count only where the light map does not
#define AmbientLightColor CatalystLightmap_Ambient( vNormalWs )
// and a reflection volume is see-through where its capture saw nothing (CatalystReflections.cs)
#define SampleEnvironmentMapLevel( vDirection, flLevel, nProbe, tCube ) CatalystLightmap_Reflection( vDirection, flLevel, nProbe, tCube )
#define EvaluateVolumes( vPosition, vNormal, vToCamera ) EvaluateVolumes( vPosition, vNormal, vToCamera ) * s_flCatalystVolumes

#endif

#endif // CATALYST_LIGHTMAP_H
""";
}
