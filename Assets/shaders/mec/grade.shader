// The last of Catalyst's picture: bloom, vignette, tone curve, colour cubes and lens reflections, in one pass over the HDR frame.
// HEADER: Description = "Catalyst bloom, tone curve, vignette, colour cubes and lens reflections";

// It comes first in the engine's tonemapping stage, after the exposure has been measured, and stands in for the engine's
// own curve: that one is set to linear, which only multiplies with the exposure, so this divides by it at the end.
// Our own code, after the formulas and the order of the game's own pass (its engine shaders Tonemap and LensReflection, which
// lie in the game's files with their names). The numbers and the cubes are the game's; see CatalystGrade for what is blended.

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

// BlackIn, WhiteIn, BlackOut and WhiteOut of the tonemap, WhiteLevel and WhiteClip
float4 CurveInOut < Attribute( "CurveInOut" ); Default4( 0.03f, 7.0f, 0.0f, 10.0f ); >;
float2 CurveLevel < Attribute( "CurveLevel" ); Default2( 8.0f, 8.4f ); >;
// 1: this curve; 0: the engine's filmic one (John Hable's), as before
float CatalystCurve < Attribute( "CatalystCurve" ); Default( 1.0f ); >;

float2 VignetteScale < Attribute( "VignetteScale" ); Default2( 2.0f, 2.0f ); >;
float VignetteExponent < Attribute( "VignetteExponent" ); Default( 1.0f ); >;
float VignetteOpacity < Attribute( "VignetteOpacity" ); Default( 0.0f ); >;

// bloom_cs's sum, how much of it (nothing without it), and the dirt on the lens it lights up
Texture2D BloomPicture < Attribute( "BloomPicture" ); >;
float3 BloomScale < Attribute( "BloomScale" ); Default3( 0.0f, 0.0f, 0.0f ); >;
// what is left of the light once the bloom has spread it, 1 for as much as the game's sum gives
float BloomKeeps < Attribute( "BloomKeeps" ); Default( 1.0f ); >;
Texture2D LensDirt < Attribute( "LensDirt" ); SrgbRead( true ); >;
float3 LensDirtFactor < Attribute( "LensDirtFactor" ); Default3( 0.0f, 0.0f, 0.0f ); >;
float3 LensDirtBias < Attribute( "LensDirtBias" ); Default3( 1.0f, 1.0f, 1.0f ); >;
float3 LensDirtExponent < Attribute( "LensDirtExponent" ); Default3( 1.0f, 1.0f, 1.0f ); >;

// two reflections in the lens: colours with MixStart and MixStop; InputScale, InputExponent, Scale (below 0: turned over), DistortionFactor; MaxOpacity
float4 ReflectionInner0 < Attribute( "ReflectionInner0" ); >;
float4 ReflectionOuter0 < Attribute( "ReflectionOuter0" ); >;
float4 ReflectionShape0 < Attribute( "ReflectionShape0" ); >;
float4 ReflectionInner1 < Attribute( "ReflectionInner1" ); >;
float4 ReflectionOuter1 < Attribute( "ReflectionOuter1" ); >;
float4 ReflectionShape1 < Attribute( "ReflectionShape1" ); >;
float2 ReflectionOpacity < Attribute( "ReflectionOpacity" ); Default2( 0.0f, 0.0f ); >;

float3 GradeBrightness < Attribute( "GradeBrightness" ); Default3( 1.0f, 1.0f, 1.0f ); >;
float3 GradeContrast < Attribute( "GradeContrast" ); Default3( 1.0f, 1.0f, 1.0f ); >;
float3 GradeSaturation < Attribute( "GradeSaturation" ); Default3( 1.0f, 1.0f, 1.0f ); >;

// up to four cubes at once and how much of each; what is left of 1 stays ungraded
Texture3D Cube0 < Attribute( "Cube0" ); >;
Texture3D Cube1 < Attribute( "Cube1" ); >;
Texture3D Cube2 < Attribute( "Cube2" ); >;
Texture3D Cube3 < Attribute( "Cube3" ); >;
float4 CubeShares < Attribute( "CubeShares" ); Default4( 0.0f, 0.0f, 0.0f, 0.0f ); >;

static const float CubeSize = 32.0f;

float3 ToDisplay( float3 x ) { x = max( x, 0.0f ); return select( x <= 0.0031308f, x * 12.92f, 1.055f * pow( max( x, 1e-8f ), 1.0f / 2.4f ) - 0.055f ); }
float3 ToLinear( float3 x ) { x = max( x, 0.0f ); return select( x <= 0.04045f, x / 12.92f, pow( ( x + 0.055f ) / 1.055f, 2.4f ) ); }

// TonemapMethod_FilmicAD: John Hable's filmic curve with black and white of one's own, the same one Unity once had as its
// neutral tonemapper. That the numbers go into it as they do there (the two 20s and the 10s) is our reading: the game's
// defaults for them are Unity's, and the shader takes the results.
float3 Curve( float3 x )
{
    float black = ( CurveInOut.x * 20.0f + 1.0f ) / ( CurveInOut.z * 10.0f + 1.0f );
    float white = ( CurveInOut.y / 20.0f ) / ( 1.0f - CurveInOut.w / 20.0f );
    float b = 0.57f - 0.2f * black, c = 0.01f + 0.23f * white, d = 0.02f + 0.18f * black;
    const float a = 0.2f, e = 0.02f, f = 0.3f;
    float w = CurveLevel.x;
    float scale = 1.0f / ( ( w * ( a * w + c * b ) + d * e ) / ( w * ( a * w + b ) + d * f ) - e / f );
    x *= scale;
    x = ( x * ( a * x + c * b ) + d * e ) / ( x * ( a * x + b ) + d * f ) - e / f;
    return x * scale / ( CurveLevel.y / 10.0f );
}

// The frame's bloom once more, through the middle of the lens to the other side: where it is bright there, a tint lies over
// the picture here, the inner colour near the middle and the outer one towards the corners
float3 Reflection( float2 uv, float4 inner, float4 outer, float4 shape, float opacity )
{
    if ( opacity <= 0.0f ) return 0.0f;
    float2 from = ( uv * 2.0f - 1.0f ) * 0.70710678f;
    float r = length( from );
    float bent = r + shape.w * ( r * r - r );
    float2 at = ( r > 0.0f ? from / r : 0.0f ) * bent * 0.70710678f / shape.z + 0.5f;
    // Of as much bloom as is seen: the day's timeline takes the bloom down to next to nothing at night, and its reflection with it. The shader
    // of the game takes the strength from outside; that this is in it is our reading (user report 2026-12-17: far too strong against the bloom).
    float l = dot( BloomPicture.SampleLevel( g_sBilinearClamp, at, 0 ).rgb * BloomScale, float3( 0.2126f, 0.7152f, 0.0722f ) );
    float seen = opacity * min( 1.0f, pow( max( l * shape.x, 1e-8f ), shape.y ) );
    float mixed = saturate( ( r - inner.w ) / max( outer.w - inner.w, 1e-4f ) );
    return lerp( inner.rgb, outer.rgb, mixed ) * seen;
}

float3 HablePart( float3 x ) { return ( x * ( 0.15f * x + 0.05f ) + 0.004f ) / ( x * ( 0.15f * x + 0.5f ) + 0.06f ) - 0.02f / 0.3f; }

float3 Cube( Texture3D cube, float3 colour )
{
    return cube.SampleLevel( g_sTrilinearClamp, colour * ( CubeSize - 1.0f ) / CubeSize + 0.5f / CubeSize, 0 ).rgb;
}

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
    float2 uv = CalculateViewportUv( i.vPositionSs.xy );
    float4 frame = g_tColorBuffer.SampleLevel( g_sPointClamp, uv, 0 );
    float exposure = g_flToneMapScalarLinear > 0.0f ? g_flToneMapScalarLinear : 1.0f;
    float3 colour = max( frame.rgb, 0.0f ) * exposure;

    bool glows = any( BloomScale > 0.0f );
    if ( glows )
    {
        float3 dirt = pow( max( LensDirt.SampleLevel( g_sTrilinearClamp, uv, 0 ).rgb, 1e-8f ), LensDirtExponent ) * LensDirtFactor + LensDirtBias;
        colour = ( colour + BloomPicture.SampleLevel( g_sBilinearClamp, uv, 0 ).rgb * BloomScale * dirt ) * BloomKeeps;
    }

    float2 edge = ( uv - 0.5f ) * VignetteScale;
    colour *= pow( max( saturate( 1.0f - dot( edge, edge ) * VignetteOpacity ), 1e-8f ), VignetteExponent );

    float3 shown = ToDisplay( CatalystCurve > 0.5f ? saturate( Curve( colour ) ) : saturate( HablePart( colour ) / HablePart( 11.2f ) ) );

    shown = ( shown * GradeBrightness - 0.5f ) * GradeContrast + 0.5f;
    shown = saturate( lerp( dot( shown, float3( 0.2126f, 0.7152f, 0.0722f ) ), shown, GradeSaturation ) );

    float3 graded = shown * saturate( 1.0f - dot( CubeShares, 1.0f ) );
    if ( CubeShares.x > 0 ) graded += Cube( Cube0, shown ) * CubeShares.x;
    if ( CubeShares.y > 0 ) graded += Cube( Cube1, shown ) * CubeShares.y;
    if ( CubeShares.z > 0 ) graded += Cube( Cube2, shown ) * CubeShares.z;
    if ( CubeShares.w > 0 ) graded += Cube( Cube3, shown ) * CubeShares.w;

    // last of all, on the finished picture
    if ( glows )
    {
        graded += Reflection( uv, ReflectionInner0, ReflectionOuter0, ReflectionShape0, ReflectionOpacity.x );
        graded += Reflection( uv, ReflectionInner1, ReflectionOuter1, ReflectionShape1, ReflectionOpacity.y );
    }

    return float4( ToLinear( graded ) / exposure, frame.a );
}
