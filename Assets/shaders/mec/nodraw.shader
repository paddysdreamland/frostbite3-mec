// HEADER: Description = "Catalyst: draws nothing - holds a second-pass mesh until its lifted shader is ready";

// Frostbite draws some materials twice (an emissive or edge pass over the same triangles). A model cannot gain a mesh
// once built, so the mount builds that mesh up front on this material, and swaps the pass material in through the
// renderer's material overrides when the shader has been lifted and compiled (LiftedMaterials). Until then: nothing.
// No depth mode, so it casts no shadow and writes no depth either.

#include "sbox/pass.slangh"

#include "sbox/common_features.slangh"

Mode( Forward );

#include "sbox/shared.slangh"

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
};

#if ( PROGRAM == VFX_PROGRAM_VS )
#include "sbox/vertex.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput v )
{
	PixelInput i = ProcessVertex( v );
	return FinalizeVertex( i );
}
#endif

#if ( PROGRAM == VFX_PROGRAM_PS )
RenderState( DepthWriteEnable, false );
RenderState( BlendEnable, true );
RenderState( SrcBlend, ZERO );
RenderState( DstBlend, ONE );

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	discard;
	return 0;
}
#endif
