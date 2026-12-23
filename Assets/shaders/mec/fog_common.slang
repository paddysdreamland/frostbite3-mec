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
