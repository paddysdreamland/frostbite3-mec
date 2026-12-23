// The helper files inlined into every lifted shader (LiftContext.Flatten): Frostbite_UnpackNormal, Frostbite_ShadeWithF0,
// Frostbite_ShadeGlass and the rest. Our own code, not Frostbite's, so it ships with the mount. Kept here as text so
// the mount has it without a file system; the ShaderLift tool reads the same strings. Edit them here.
namespace Frostbite3.ShaderLift;

public static class Includes
{
	public static string[] Lines( string file ) => file switch
	{
		"Object.hlsl" => Split( LiftContext.EngineFeatures ? ForBorealis( Object ) : Object ),
		"Glass.hlsl" => Split( LiftContext.EngineFeatures ? Glass.Replace( "\r\n", "\n" ).Replace( GlassStart, GlassStart + "\n\t#ifdef CATALYST_LIGHTMAP_H\n\t\tCatalystLightmap_Surface( m.WorldPosition, m.Normal );\n\t#endif\n" ) : Glass ),
		"CatalystFog.hlsl" => Split( CatalystFog ),
		_ => null,
	};

	const string GlassStart = "float4 Frostbite_ShadeGlass( Material m, float3 vF0, float flCoverage, float3 vTransmission, float2 vScreenUv )\n{\n\tDecals::Apply( m.WorldPosition, m );";

	/// <summary>
	/// For the mount: what ShadingModelStandard::Shade does on Borealis before it lights anything, which a shader with a Shade
	/// of its own has to do too. It keeps the normal and roughness that the opaque pass writes for screen-space reflections
	/// (without them no lifted surface took any, 2026-12-15), and leaves the depth pass before the lighting, not after.
	/// </summary>
	static string ForBorealis( string text )
	{
		const string start = "float4 Frostbite_ShadeWithF0( Material m, float3 vF0 )\n{\n\tDecals::Apply( m.WorldPosition, m );\n\tAdjustAlphaToCoverage( m );\n";
		text = text.Replace( "\r\n", "\n" );
		if ( !text.Contains( start ) ) throw new System.InvalidOperationException( "Frostbite_ShadeWithF0 has changed: Includes.ForBorealis no longer fits it" );
		return text.Replace( start, """
float4 Frostbite_ShadeWithF0( Material m, float3 vF0 )
{
	if ( !DepthNormals::WantsDepthNormals() )
		Decals::Apply( m.WorldPosition, m );
	AdjustAlphaToCoverage( m );

	if ( DepthNormals::WantsDepthNormals() )
		return DepthNormals::Output( m.Normal, m.Roughness, m.Opacity );

	#ifdef FORWARD_NORMALS_KEEP
		ForwardNormalsKeep( m.Normal, m.Roughness );
	#endif
	#ifdef CATALYST_LIGHTMAP_H
		CatalystLightmap_Surface( m.WorldPosition, m.Normal );
	#endif

""".Replace( "\r\n", "\n" ) );
	}

	static string[] Split( string text ) => text.Replace( "\r\n", "\n" ).Split( '\n' );

	const string Object = """
//=========================================================================================================
// Frostbite object shading - the parts every SS_Object* shader does identically.
//
// Recovered by disassembling Mirror's Edge Catalyst's compiled pixel shaders (fxc /dumpbin).
// None of it is guessable from a shader's declared interface: the interface names the inputs and
// says nothing about what drives what.
//
// Functions only. Texture and parameter declarations stay in each .shader, because the family
// prunes as often as it extends - SS_Object_Emissive_Animated has no NormalDetail, SS_Object_Glass
// no DiffuseColor - and a shared block that declared them would hand those shaders parameters the
// originals never had.
//
// The reason to centralise the math is leverage: an error in the normal unpack here is one fix
// rather than 442.
//=========================================================================================================

#ifndef FROSTBITE_OBJECT_H
#define FROSTBITE_OBJECT_H

//---------------------------------------------------------------------------------------------
// Frostbite works in metres; this project imports at 37.5 units per metre. Any world-space RATE -
// a tiling scale, a fade distance, a cell size - has to divide through this, or it runs 37.5x too
// fast. Axis conventions are a separate correction and do not substitute for it.
//---------------------------------------------------------------------------------------------
#ifndef FB_UNITS_PER_METRE
#define FB_UNITS_PER_METRE 37.5
#endif

//---------------------------------------------------------------------------------------------
// Tangent normal: X from red * alpha, Y from green, Z rebuilt.
//
// The multiply is the part that hides. Where alpha is 1 it changes nothing, so reading red alone
// looks correct on most textures and wrong on the ones that carry a scale there - and it reads as
// bad tangents rather than a bad unpack.
//
// Bytecode: mul r3.x, r3.z, r3.x  /  mad r3.xy, r3.xyxx, l(2,2,..), l(-1,-1,..)
//---------------------------------------------------------------------------------------------
float3 Frostbite_UnpackNormal( float4 vPacked )
{
	float2 vXY = float2( vPacked.r * vPacked.a, vPacked.g ) * 2.0 - 1.0;
	return float3( vXY, sqrt( saturate( 1.0 - dot( vXY, vXY ) ) ) );
}

//---------------------------------------------------------------------------------------------
// Reoriented normal mapping - rotate the base normal into the detail normal's frame.
//
// Written as the explicit basis because that is what the compiler emits; it never forms the usual
// t/u intermediates. Mathematically the Barre-Brisebois & Hill form, kept in this shape so it can
// be checked against a disassembly line for line.
//
// Not interchangeable with adding tangent XY and multiplying Z. That flattens detail on steep base
// normals, which is exactly where a wall or a road shows it.
//---------------------------------------------------------------------------------------------
float3 Frostbite_ReorientNormal( float3 vBase, float3 vDetail )
{
	float flRcpZ = 1.0 / ( vDetail.z + 1.0 );

	float3 vBasisX = float3( 1.0 - vDetail.x * vDetail.x * flRcpZ, -vDetail.x * vDetail.y * flRcpZ, -vDetail.x );
	float3 vBasisY = float3( -vDetail.x * vDetail.y * flRcpZ, 1.0 - vDetail.y * vDetail.y * flRcpZ, -vDetail.y );

	return vBase.x * vBasisX + vBase.y * vBasisY + vBase.z * vDetail;
}

//---------------------------------------------------------------------------------------------
// Blend an already-unpacked detail normal onto a base normal.
//
// Strength interpolates the *result*. Scaling the detail's tangent XY before combining is a
// different curve that never reaches the original's look at any strength value.
//---------------------------------------------------------------------------------------------
float3 Frostbite_ApplyDetailNormal( float3 vBase, float3 vDetail, float flStrength )
{
	return lerp( vBase, Frostbite_ReorientNormal( vBase, vDetail ), flStrength );
}

//---------------------------------------------------------------------------------------------
// Smoothness (RSM green) to the roughness s&box wants.
//
// The bytecode squares this - "add r1.w, -r1.w, l(1.0)" then "mul r2.y, r1.w, r1.w" - and that
// must NOT be copied. It is Frostbite converting perceptual roughness to the BRDF's alpha, and
// Source 2 performs the same conversion itself in ComputeGGXBRDF (common/BRDF.hlsl:
// vAlpha = vRoughness * vRoughness). Copying it squares twice and everything reads rougher.
//
// This is the general boundary when porting from bytecode: the blob holds Frostbite's whole pixel
// path including its BRDF preparation, and transcription has to stop where Shade() picks up.
//---------------------------------------------------------------------------------------------
float Frostbite_Roughness( float flSmoothness )
{
	return saturate( 1.0 - flSmoothness );
}

//---------------------------------------------------------------------------------------------
// Detail normal taken straight off the texture: RGB * 2 - 1, nothing rebuilt.
//
// Not the same unpack as Frostbite_UnpackNormal above, and the difference is not cosmetic.
// SS_Object's detail map goes through the base unpack - red * alpha, Z rebuilt from XY - while
// SS_Object_Glass reads all three channels and keeps the stored Z:
//
//   mad r4.xyz, r4.xyzx, l(2,2,2,0), l(-1,-1,-1,0)
//
// Keeping the stored Z matters because the reorient below divides by ( z + 1 ). A rebuilt Z is
// non-negative by construction, so a rebuilt detail normal can never lean past the tangent plane;
// a stored one can, and it is what makes the divisor approach zero.
//---------------------------------------------------------------------------------------------
float3 Frostbite_UnpackDetailNormalRGB( float4 vPacked )
{
	return vPacked.rgb * 2.0 - 1.0;
}

//---------------------------------------------------------------------------------------------
// Frostbite reflectance (RSM red) to dielectric F0.
//
//   f0 = 0.16 * reflectance^2
//
// Reflectance 0.5 lands on the 0.04 s&box hardwires for dielectrics, which is why the common case
// sits mid-range in an 8-bit channel rather than down at 4%.
//
// Unlike the roughness square, this one IS ours to copy: it is decoding, not BRDF preparation -
// s&box performs no reflectance step at all, it has no input for one. Reaching the result needs
// the CombinerInput override, since Material has no F0 field; see the shade function in
// SS_Object_Glass, which is ShadingModelStandard::Shade with vSpecularColor assigned.
//---------------------------------------------------------------------------------------------
float Frostbite_ReflectanceToF0( float flReflectance )
{
	return 0.16 * flReflectance * flReflectance;
}

//---------------------------------------------------------------------------------------------
// World-projected triplanar sample, two channels.
//
// The horizontal plane is the base; the two vertical planes are averaged by their own normal
// weights and faded in by how far the surface tips off horizontal. Constants are the original's,
// including the -0.3 the caller folds into vScale and the 0.001 guarding the divide.
//
//   min r9.xy, |v3.zxzz|, l(1,1,0,0)
//   div_sat r3.x, r3.x, r3.z          ( sum + 0.001 )
//   min r3.y, r3.y, l(1.000000)
//   mad r1.w, r3.y, r3.x, r1.w        lerp( base, sides, min( sum, 1 ) )
//
// AXES ARE REMAPPED, and this is the one place in the port where they had to be. Frostbite is Y up
// and s&box is Z up, so the plane roles move: the original's XZ ground plane is XY here, its XY
// side plane is XZ, and its ZY side plane is YZ. The offset parameters keep the original letters
// because materials name them, but each one now offsets the plane with the matching ROLE. Taking
// the letters literally projects the ground texture onto a wall.
//
// Weights come off the GEOMETRIC normal - the original reads them from a separate interpolant
// rather than from the register holding the shaded normal, so detail maps do not wobble the blend.
//
// Frequency is in world units. s&box units are inches where Frostbite's were metres, so a tiling
// value carried straight over from a Catalyst material tiles about 39 times too slowly.
//---------------------------------------------------------------------------------------------
float2 Frostbite_SampleTriplanar( Texture2D tex, SamplerState s, float3 vWorldPos, float3 vGeoNormal,
	float2 vScale, float2 vOffsetXZ, float2 vOffsetXY, float2 vOffsetZY,
	float2 vFlatUV, bool bWorldProjection )
{
	float2 vBase = Tex2DS( tex, s, bWorldProjection ? ( vWorldPos.xy * vScale + vOffsetXZ ) : vFlatUV ).rg;

	if ( bWorldProjection )
	{
		float2 vA = Tex2DS( tex, s, vWorldPos.xz * vScale + vOffsetXY ).rg;
		float2 vB = Tex2DS( tex, s, vWorldPos.yz * vScale + vOffsetZY ).rg;

		float2 vWeights = min( abs( float2( vGeoNormal.y, vGeoNormal.x ) ), 1.0 );
		float flSum = vWeights.x + vWeights.y;

		float2 vSides = saturate( ( vA * vWeights.x + vB * vWeights.y ) / ( flSum + 0.001 ) );

		vBase = lerp( vBase, vSides, min( flSum, 1.0 ) );
	}

	return vBase;
}

//---------------------------------------------------------------------------------------------
// ShadingModelStandard::Shade with one line changed: vSpecularColor is assigned rather than
// derived. That is the only way to reach F0 - Material has no field for it and s&box hardwires
// 0.04 for every dielectric.
//
// Needed by any shader that reads RSM reflectance. Frostbite remaps it as 0.16 * r^2, so its
// common 0.8 default is F0 0.1024 - two and a half times what s&box would assume, and on a mostly
// specular surface like water that is the difference between the material reading right and
// reading dead.
//
// Kept as a near copy of shadingmodel.hlsl on purpose; the lighting, the AO handling and the
// ordering are the engine's, and anything that drifts from them is a bug rather than a port
// decision. Tools vis is not handled here - callers send that case to the engine's own Shade
// first, because DoToolsVis is a static on ShadingModelStandard and reaching into it from outside
// has taken the editor down before.
//---------------------------------------------------------------------------------------------
float4 Frostbite_ShadeWithF0( Material m, float3 vF0 )
{
	Decals::Apply( m.WorldPosition, m );
	AdjustAlphaToCoverage( m );

	LightingTerms_t lightingTerms = InitLightingTerms();
	CombinerInput combinerInput = ShadingModelStandard::MaterialToCombinerInput( m );

	// CalculateDiffuseAndSpecularFromAlbedoAndMetalness has just written
	// lerp( 0.04, albedo, metalness ) here. Frostbite computes the same lerp with its own
	// reflectance-derived dielectric term in place of the 0.04, so only this line changes;
	// vDiffuseColor is already albedo * ( 1 - metalness ), which is what Frostbite uses.
	combinerInput.vSpecularColor = vF0;

	ComputeDirectLighting( lightingTerms, combinerInput );
	CalculateIndirectLighting( lightingTerms, combinerInput );

	float4 color;
	{
		float3 vDiffuseAO = CalculateDiffuseAmbientOcclusion( combinerInput, lightingTerms );
		lightingTerms.vIndirectDiffuse.rgb *= vDiffuseAO.rgb;
		lightingTerms.vDiffuse.rgb *= lerp( float3( 1.0, 1.0, 1.0 ), vDiffuseAO.rgb, combinerInput.flAmbientOcclusionDirectDiffuse );

		float3 vSpecularAO = CalculateSpecularAmbientOcclusion( combinerInput, lightingTerms );
		lightingTerms.vIndirectSpecular.rgb *= vSpecularAO.rgb;
		lightingTerms.vSpecular.rgb *= lerp( float3( 1.0, 1.0, 1.0 ), vSpecularAO.rgb, combinerInput.flAmbientOcclusionDirectSpecular );

		float3 vDiffuse = ( ( lightingTerms.vDiffuse.rgb + lightingTerms.vIndirectDiffuse.rgb ) * combinerInput.vDiffuseColor.rgb ) + combinerInput.vEmissive.rgb;
		float3 vSpecular = lightingTerms.vSpecular.rgb + lightingTerms.vIndirectSpecular.rgb;

		color = float4( vDiffuse + vSpecular, m.Opacity );
	}

	if ( DepthNormals::WantsDepthNormals() )
		return DepthNormals::Output( m.Normal, m.Roughness, color.a );

	if ( g_bWireframeMode )
		return g_vWireframeColor;

	return DoAtmospherics( m.WorldPosition, m.ScreenPosition.xy, color );
}

//---------------------------------------------------------------------------------------------
// Roughness for a surface Frostbite marked perfectly smooth.
//
// Frostbite_Roughness( 1.0 ) is exactly 0, and in s&box that is not a mirror - it is nothing.
// ComputeGGXBRDF takes vAlpha = roughness^2 = 0 straight into the numerator:
//
//   vD = vAlpha / ( NdotH^2 * ( vAlpha^2 - 1 ) + 1 )     -> 0
//
// so every punctual light contributes zero specular, and the only thing left is a cubemap sample
// that needs a reflection probe to exist. A smoothness-1 water plane with a dark albedo therefore
// renders pure black in a scene without probes, which is exactly what happened.
//
// This is an s&box behaviour, not a Frostbite one. Frostbite's deferred resolve fed the same
// smoothness-1 surface from SSR and local IBL, neither of which cares that alpha is 0. Putting a
// small floor under the roughness is the s&box-side equivalent of what that engine did for free,
// so it belongs on the "replace with the engine's equivalent" side of the line rather than being
// a change to the original's math.
//
// 0.02 is chosen to be the smallest value that still gives a punctual light a visible glint;
// visually it is still a mirror.
//---------------------------------------------------------------------------------------------
float Frostbite_RoughnessMirrorSafe( float flSmoothness )
{
	return max( Frostbite_Roughness( flSmoothness ), 0.02 );
}

//---------------------------------------------------------------------------------------------
// PORT-ONLY. A distinct colour per texture-array slice, for the fb_texture_arrays_debug readout.
//
// Lives here rather than beside the rest of the array code in buildingarray.hlsl because
// SS_Object_Array includes only this file, and both families need the same readout to be
// comparable.
//
// It replaces saturate( slice * 0.25 ), which could not tell slice 4 from 5, 6, 7 or 8 - every one
// of them saturated to pure green. That is not cosmetic: the tables reaching the high slices are
// exactly the ones worth checking, so the readout was blind precisely where it was needed. A
// facade drawing slice 7 beside one drawing 8 read as the same colour, which is what made
// DT_Area07_Building_24B look like one flat surface while its table said [2, 0, 7, 0, 7, 2].
//
// Nine hues rather than a ramp, because neighbouring slices have to be told apart at a glance and
// a gradient cannot do that. Grey means a slice past the declared table, which nothing should
// produce.
//---------------------------------------------------------------------------------------------
float3 Frostbite_DebugSliceColour( float flSlice )
{
	int nSlice = (int)round( flSlice );

	if ( nSlice == 0 ) return float3( 1.0, 0.0, 0.0 );   // red
	if ( nSlice == 1 ) return float3( 1.0, 0.5, 0.0 );   // orange
	if ( nSlice == 2 ) return float3( 1.0, 1.0, 0.0 );   // yellow
	if ( nSlice == 3 ) return float3( 0.0, 1.0, 0.0 );   // green
	if ( nSlice == 4 ) return float3( 0.0, 1.0, 1.0 );   // cyan
	if ( nSlice == 5 ) return float3( 0.0, 0.3, 1.0 );   // blue
	if ( nSlice == 6 ) return float3( 0.6, 0.0, 1.0 );   // violet
	if ( nSlice == 7 ) return float3( 1.0, 0.0, 1.0 );   // magenta
	if ( nSlice == 8 ) return float3( 1.0, 1.0, 1.0 );   // white

	return float3( 0.3, 0.3, 0.3 );                      // grey - past the declared table
}

//---------------------------------------------------------------------------------------------
// The live screen (LMS) slot, which Frostbite fills at runtime from a LinearMediaBillboardFeed.
//
// FrostbiteLinearMedia sets the texture and the bound flag per object from the video its channel
// plays. Unbound it reads as empty, which is what the screens' own fallback, T_Black, shows. The
// frames arrive as gamma-encoded bytes with no sRGB view, so the colour is decoded here, the same
// as the texture arrays; alpha is coverage and stays linear.
//---------------------------------------------------------------------------------------------
float4 Frostbite_LmsSample( Texture2D tScreen, SamplerState s, float2 vUV, float flBound )
{
	if ( flBound < 0.5 )
		return 0;

	float4 vSample = tScreen.Sample( s, vUV );
	return float4( SrgbGammaToLinear( vSample.rgb ), vSample.a );
}

#endif // FROSTBITE_OBJECT_H
"""; // end Object.hlsl

	const string Glass = """
//=========================================================================================================
// Frostbite glass compositing - the parts every SS_Object_Glass* shader does identically.
//
// Split out of SS_Object_Glass once SS_Object_Glass_SP_GlassWall needed the same 40 lines. The
// lighting composite here is delicate enough that two copies would be two things to get wrong.
//
// What is shared is the COMPOSITE, not the wiring. The GlassPermutations/ shaders reuse Frostbite's
// glass node idioms with genuinely different graphs - GlassWall drives albedo from
// AbsorbtionColor * 0.08 while keeping the standard reflectance path, a combination
// SS_Object_Glass cannot produce from any setting of its own parameters. Each shader still builds
// its own albedo, F0, coverage and transmission; this file only takes them and shades.
//=========================================================================================================

#ifndef FROSTBITE_GLASS_H
#define FROSTBITE_GLASS_H

//---------------------------------------------------------------------------------------------
// The scene behind the glass.
//
// Frostbite writes a second render target and lets the blend unit multiply the destination by it:
// result = o0 + dst * o1. s&box has no dual-source path, so the destination is read here instead
// and the blend resolved in the shader. Any shader including this file must declare
//
//   BoolAttribute( bWantsFBCopyTexture, true );
//
// or the texture binds to nothing and the glass comes out black behind.
//---------------------------------------------------------------------------------------------
Texture2D g_tFrameBufferCopyTexture < Attribute( "FrameBufferCopyTexture" ); SrgbRead( False ); >;

float2 Frostbite_GlassScreenUv( float4 vPositionSs )
{
	return vPositionSs.xy * g_vInvViewportSize.xy * g_vFrameBufferCopyInvSizeAndUvScale.zw;
}

//---------------------------------------------------------------------------------------------
// Grazing-angle curve, shared by the absorption fade.
//
//   add r2.w, -r1.w, l(1.001000)      1.001, not 1.0 - face-on never reaches exactly zero
//   mul r2.w, r2.w, r2.w              ^2
//   mul r2.w, r2.w, r2.w              ^4
//   min r2.w, r2.w, l(1.000000)
//
// Takes N.V unclamped and unsigned, unlike the coverage Fresnel below which takes |N.V|.
//---------------------------------------------------------------------------------------------
float Frostbite_GlassGrazing( float flNoV )
{
	float f = 1.001 - flNoV;
	f = f * f;
	return min( f * f, 1.0 );
}

//---------------------------------------------------------------------------------------------
// Coverage: how much of the pixel is surface rather than transmission.
//
// Whichever is larger, the brightest F0 channel or the opacity, lifted toward 1 by a Schlick
// fifth power on |N.V| - so a window goes opaque at grazing angles however clear its centre is.
//
//   max r0.w, r3.w, r3.y  /  max r0.w, r0.w, r3.x  /  max r0.w, r0.w, r2.x
//   add r1.w, -|r1.w|, l(1.000000)   ... ^5
//   add r2.x, -r0.w, l(1.000000)
//   mad r0.w, r2.x, r1.w, r0.w
//
// SS_Object_Glass_SP_GlassWall folds the whole thing to mad( f5, 0.8976, 0.1024 ), which is this
// function with F0 0.1024 and opacity 0 - a useful check that the form is right.
//---------------------------------------------------------------------------------------------
float Frostbite_GlassCoverage( float3 vF0, float flOpacity, float flNoV )
{
	float flCoverage = max( max( max( vF0.r, vF0.g ), vF0.b ), flOpacity );

	float f = 1.0 - abs( flNoV );
	float f2 = f * f;
	f = f * f2 * f2;

	return flCoverage + ( 1.0 - flCoverage ) * f;
}

//---------------------------------------------------------------------------------------------
// ShadingModelStandard::Shade with three changes, and nothing else touched. Kept as a near copy
// of shadingmodel.hlsl on purpose - the lighting, the AO handling and the ordering are the
// engine's, and anything that drifts from them is a bug rather than a port decision.
//
//   1. vSpecularColor is assigned rather than derived, which is the only way to reach F0.
//   2. Coverage scales the diffuse term. Specular and emission are untouched.
//   3. The transmission is composited against the framebuffer copy, standing in for the
//      dual-source blend.
//
// Tools vis is not handled here; callers send that case to the engine's own Shade first.
// DoToolsVis is a static on ShadingModelStandard and reaching into it from outside has taken the
// editor down before.
//---------------------------------------------------------------------------------------------
float4 Frostbite_ShadeGlass( Material m, float3 vF0, float flCoverage, float3 vTransmission, float2 vScreenUv )
{
	Decals::Apply( m.WorldPosition, m );
	AdjustAlphaToCoverage( m );

	LightingTerms_t lightingTerms = InitLightingTerms();
	CombinerInput combinerInput = ShadingModelStandard::MaterialToCombinerInput( m );

	// (1) CalculateDiffuseAndSpecularFromAlbedoAndMetalness has just written
	//     lerp( 0.04, albedo, metalness ) here. Frostbite computes the same lerp with its own
	//     reflectance-derived dielectric term in place of the 0.04, so only this line changes;
	//     vDiffuseColor is already albedo * ( 1 - metalness ), which is what Frostbite uses.
	combinerInput.vSpecularColor = vF0;

	ComputeDirectLighting( lightingTerms, combinerInput );
	CalculateIndirectLighting( lightingTerms, combinerInput );

	float4 color;
	{
		float3 vDiffuseAO = CalculateDiffuseAmbientOcclusion( combinerInput, lightingTerms );
		lightingTerms.vIndirectDiffuse.rgb *= vDiffuseAO.rgb;
		lightingTerms.vDiffuse.rgb *= lerp( float3( 1.0, 1.0, 1.0 ), vDiffuseAO.rgb, combinerInput.flAmbientOcclusionDirectDiffuse );

		float3 vSpecularAO = CalculateSpecularAmbientOcclusion( combinerInput, lightingTerms );
		lightingTerms.vIndirectSpecular.rgb *= vSpecularAO.rgb;
		lightingTerms.vSpecular.rgb *= lerp( float3( 1.0, 1.0, 1.0 ), vSpecularAO.rgb, combinerInput.flAmbientOcclusionDirectSpecular );

		// (2) Coverage multiplies the diffuse sum and nothing else:
		//
		//       mul r1.xyz, r0.wwww, r1.xyzx           diffuse *= coverage
		//       mad r1.xyz, r7.xyzx, cb1[6].xxxx, r1   + emissive * EmissiveIntensity
		//       add r0.xyz, r0.xyzx, r1.xyzx           + specular
		//
		// so emission is added after the scale and specular never sees it at all.
		float3 vDiffuse = ( ( lightingTerms.vDiffuse.rgb + lightingTerms.vIndirectDiffuse.rgb ) * combinerInput.vDiffuseColor.rgb ) * flCoverage + combinerInput.vEmissive.rgb;
		float3 vSpecular = lightingTerms.vSpecular.rgb + lightingTerms.vIndirectSpecular.rgb;

		color = float4( vDiffuse + vSpecular, 1.0 );
	}

	// Coverage rather than m.Opacity: it is the shader's actual statement about how much of the
	// pixel is surface, and m.Opacity is only one of the terms feeding it.
	if ( DepthNormals::WantsDepthNormals() )
		return DepthNormals::Output( m.Normal, m.Roughness, flCoverage );

	if ( g_bWireframeMode )
		return g_vWireframeColor;

	color = DoAtmospherics( m.WorldPosition, m.ScreenPosition.xy, color );

	// (3) The dual-source blend, split in two. Fog is applied to the source before this and not to
	//     the transmission, which is the original's order too - what is behind the glass was fogged
	//     when it was drawn.
	//
	//     result = o0 + dst * T cannot be blended per channel, but the smallest channel of T can:
	//     that part goes through ONE, INV_SRC_ALPHA, against the real destination. Only what is left
	//     of the tint reads the framebuffer copy.
	//
	//     The copy is taken once, before any glass draws, so resolving all of T against it made
	//     every pane overwrite the panes behind it, specular included. Neutral glass is now exact
	//     through any number of layers. A tint's residue still sees only the opaque scene, so
	//     coloured panes tint what is behind them slightly less than the original. This is the
	//     same split as the engine's own GLASS_LAYERED.
	float flTransmitted = saturate( min( vTransmission.r, min( vTransmission.g, vTransmission.b ) ) );
	float3 vBehind = g_tFrameBufferCopyTexture.SampleLevel( g_sBilinearMirror, vScreenUv, 0 ).rgb;
	color.rgb += vBehind * max( vTransmission - flTransmitted.xxx, 0.0 );
	color.a = 1.0 - flTransmitted;

	return color;
}

#endif // FROSTBITE_GLASS_H
"""; // end Glass.hlsl

	// The mount's fog in a lifted shader (LiftContext.CatalystFog): the shared maths, fed by the CatalystFog_* scene
	// attributes CatalystLevel sets each frame - the same values its fog pass gets - and applied by CATALYST_FOG_MODE.
	const string CatalystFog = """
//=========================================================================================================
// Catalyst's fog, for a shader that blends: it fogs itself at its own distance, as Catalyst's forward shaders do,
// with the maths the mount's fog pass uses for what is opaque. Mode (set by ShaderLift per shader):
//   0 opaque - the fog pass does it   1 blended   2 additive - dimmed only   3 multiply - toward 1   4 premultiplied
//=========================================================================================================
#include "shaders/mec/fog_common.slang"
#ifndef CATALYST_FOG_MODE
	#define CATALYST_FOG_MODE 0
#endif

#if CATALYST_FOG_MODE != 0
float3 CatalystFog_Rayleigh < Attribute( "CatalystFog_Rayleigh" ); Default3( 5.8e-6, 13.5e-6, 33.1e-6 ); >;
float CatalystFog_Mie < Attribute( "CatalystFog_Mie" ); Default( 4e-6 ); >;
float CatalystFog_MieG < Attribute( "CatalystFog_MieG" ); Default( 0.854 ); >;
float CatalystFog_RayleighHeight < Attribute( "CatalystFog_RayleighHeight" ); Default( 10000 ); >;
float CatalystFog_MieHeight < Attribute( "CatalystFog_MieHeight" ); Default( 1200 ); >;
float3 CatalystFog_AirExtinction < Attribute( "CatalystFog_AirExtinction" ); Default3( 1.265e-5, 3.0e-5, 3.38e-5 ); >;
float CatalystFog_MieExtinction < Attribute( "CatalystFog_MieExtinction" ); Default( 1.111 ); >;
float CatalystFog_PlanetRadius < Attribute( "CatalystFog_PlanetRadius" ); Default( 6390000 ); >;
float CatalystFog_AtmosphereRadius < Attribute( "CatalystFog_AtmosphereRadius" ); Default( 6480000 ); >;
float3 CatalystFog_RayleighPolarization < Attribute( "CatalystFog_RayleighPolarization" ); Default3( 1, 1, 1 ); >;
float3 CatalystFog_MiePolarization < Attribute( "CatalystFog_MiePolarization" ); Default3( 0, 0, 0 ); >;
float CatalystFog_AerialPerspectiveScale < Attribute( "CatalystFog_AerialPerspectiveScale" ); Default( 2.5 ); >;
float CatalystFog_FogStartDistance < Attribute( "CatalystFog_FogStartDistance" ); Default( 0 ); >;
float3 CatalystFog_HeightFogColorMult < Attribute( "CatalystFog_HeightFogColorMult" ); Default3( 1, 1, 1 ); >;
float3 CatalystFog_HeightFogColorAdd < Attribute( "CatalystFog_HeightFogColorAdd" ); Default3( 0, 0, 0 ); >;
float CatalystFog_MinHeightFogTransmittance < Attribute( "CatalystFog_MinHeightFogTransmittance" ); Default( 0 ); >;
float3 CatalystFog_SunDirection < Attribute( "CatalystFog_SunDirection" ); Default3( 0, 0, 1 ); >;
float3 CatalystFog_SunColor < Attribute( "CatalystFog_SunColor" ); Default3( 0, 0, 0 ); >;
float3 CatalystFog_MoonDirection < Attribute( "CatalystFog_MoonDirection" ); Default3( 0, 0, -1 ); >;
float3 CatalystFog_MoonColor < Attribute( "CatalystFog_MoonColor" ); Default3( 0, 0, 0 ); >;
float3 CatalystFog_HorizonSunRayleigh < Attribute( "CatalystFog_HorizonSunRayleigh" ); Default3( 0, 0, 0 ); >;
float3 CatalystFog_HorizonSunMie < Attribute( "CatalystFog_HorizonSunMie" ); Default3( 0, 0, 0 ); >;
float3 CatalystFog_HorizonMoonRayleigh < Attribute( "CatalystFog_HorizonMoonRayleigh" ); Default3( 0, 0, 0 ); >;
float3 CatalystFog_HorizonMoonMie < Attribute( "CatalystFog_HorizonMoonMie" ); Default3( 0, 0, 0 ); >;
float CatalystFog_HeightFogEnable < Attribute( "CatalystFog_HeightFogEnable" ); Default( 1 ); >;
float CatalystFog_HeightFogAltitude < Attribute( "CatalystFog_HeightFogAltitude" ); Default( 0 ); >;
float CatalystFog_HeightFogDepth < Attribute( "CatalystFog_HeightFogDepth" ); Default( 180 ); >;
float CatalystFog_HeightFogVisibilityRange < Attribute( "CatalystFog_HeightFogVisibilityRange" ); Default( 6000 ); >;
float CatalystFog_HeightFogSoftness < Attribute( "CatalystFog_HeightFogSoftness" ); Default( 0.4 ); >;
float CatalystFog_FogEnable < Attribute( "CatalystFog_FogEnable" ); Default( 0 ); >;   // off where no Catalyst level sets it
float CatalystFog_MetresPerUnit < Attribute( "CatalystFog_MetresPerUnit" ); Default( 0.0266667 ); >;
float CatalystFog_GroundAltitude < Attribute( "CatalystFog_GroundAltitude" ); Default( 0 ); >;

CatalystFogParams CatalystFog_Params()
{
	CatalystFogParams P;
	P.Rayleigh = CatalystFog_Rayleigh; P.Mie = CatalystFog_Mie; P.MieG = CatalystFog_MieG;
	P.RayleighHeight = CatalystFog_RayleighHeight; P.MieHeight = CatalystFog_MieHeight;
	P.AirExtinction = CatalystFog_AirExtinction; P.MieExtinction = CatalystFog_MieExtinction;
	P.PlanetRadius = CatalystFog_PlanetRadius; P.AtmosphereRadius = CatalystFog_AtmosphereRadius;
	P.RayleighPolarization = CatalystFog_RayleighPolarization; P.MiePolarization = CatalystFog_MiePolarization;
	P.AerialPerspectiveScale = CatalystFog_AerialPerspectiveScale; P.FogStartDistance = CatalystFog_FogStartDistance;
	P.HeightFogColorMult = CatalystFog_HeightFogColorMult; P.HeightFogColorAdd = CatalystFog_HeightFogColorAdd;
	P.MinHeightFogTransmittance = CatalystFog_MinHeightFogTransmittance;
	P.SunDirection = CatalystFog_SunDirection; P.SunColor = CatalystFog_SunColor;
	P.MoonDirection = CatalystFog_MoonDirection; P.MoonColor = CatalystFog_MoonColor;
	P.HorizonSunRayleigh = CatalystFog_HorizonSunRayleigh; P.HorizonSunMie = CatalystFog_HorizonSunMie;
	P.HorizonMoonRayleigh = CatalystFog_HorizonMoonRayleigh; P.HorizonMoonMie = CatalystFog_HorizonMoonMie;
	P.HeightFogEnable = CatalystFog_HeightFogEnable; P.HeightFogAltitude = CatalystFog_HeightFogAltitude;
	P.HeightFogDepth = CatalystFog_HeightFogDepth; P.HeightFogVisibilityRange = CatalystFog_HeightFogVisibilityRange;
	P.HeightFogSoftness = CatalystFog_HeightFogSoftness;
	P.FogEnable = CatalystFog_FogEnable; P.MetresPerUnit = CatalystFog_MetresPerUnit; P.GroundAltitude = CatalystFog_GroundAltitude;
	return P;
}
#endif

float4 CatalystFog_Apply( float3 vPositionWs, float4 color )
{
#if CATALYST_FOG_MODE == 0
	return color;
#else
	CatalystFogParams P = CatalystFog_Params();
	if ( P.FogEnable <= 0 ) return color;
	float3 toPoint = vPositionWs - g_vCameraPositionWs;
	float dist = length( toPoint );
	float transmittance; float3 inscatter;
	CatalystFog_Point( P, g_vCameraPositionWs, toPoint / max( dist, 1e-3f ), dist, transmittance, inscatter );
	#if CATALYST_FOG_MODE == 2
		return float4( color.rgb * transmittance, color.a );
	#elif CATALYST_FOG_MODE == 3
		return float4( lerp( float3( 1, 1, 1 ), color.rgb, transmittance ), color.a );
	#elif CATALYST_FOG_MODE == 4
		return float4( color.rgb * transmittance + inscatter * color.a, color.a );
	#else
		return float4( color.rgb * transmittance + inscatter, color.a );
	#endif
#endif
}
"""; // end CatalystFog.hlsl
}
