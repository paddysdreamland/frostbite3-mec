// exposure_cs: the mount's exposure meter (our own code; no game shader code).
// HEADER: DevShader = true;
// HEADER: Description = "Catalyst mount: log-luminance histogram of the HDR frame for the exposure meter";
//
// One thread per 2x2 pixels of the frame (dispatched at half resolution). Each sample's luminance goes into a
// log2 bin between LogMin and LogMax; zero or darker pixels land in bin 0, brighter ones in the last bin, as
// a clamped histogram does. The buffer is never cleared: the CPU reads it now and then and takes the difference
// from the previous read (uint arithmetic wraps, so the difference stays right).
// The metered region is the game's: a centred square whose side is MeterScale (SpotMeterScale, 0.85) times the frame's
// shorter edge, with Rec.709 luminance (read in the game's GpuHistogramCS and its dispatch; this code is our own).

#include "sbox/pass.slangh"

Mode( Default );

#define BINS 128

Texture2D ColorBuffer < Attribute( "ColorBuffer" ); >;
RWStructuredBuffer<uint> Histogram < Attribute( "Histogram" ); >;
float LogMin < Attribute( "LogMin" ); Default( -12.0 ); >;
float LogMax < Attribute( "LogMax" ); Default( 12.0 ); >;
float MeterScale < Attribute( "MeterScale" ); Default( 0.85 ); >;

[numthreads( 8, 8, 1 )]
[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
{
	uint w, h;
	ColorBuffer.GetDimensions( w, h );
	uint2 p = id.xy * 2;
	if ( p.x >= w || p.y >= h ) return;

	float reach = 0.5 * MeterScale * (float)min( w, h );
	if ( any( abs( float2( p ) + 0.5 - 0.5 * float2( w, h ) ) > reach ) ) return;

	float3 c = ColorBuffer.Load( int3( p, 0 ) ).rgb;
	float l = dot( max( c, 0.0 ), float3( 0.2126, 0.7152, 0.0722 ) );
	float lg = l > 0.0 ? log2( l ) : LogMin;
	if ( !( lg == lg ) ) lg = LogMin; // NaN
	uint bin = (uint)clamp( floor( ( lg - LogMin ) / ( LogMax - LogMin ) * BINS ), 0.0, BINS - 1.0 );
	InterlockedAdd( Histogram[bin], 1u );
}
