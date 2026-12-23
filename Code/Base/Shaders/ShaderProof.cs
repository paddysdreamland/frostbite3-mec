using System;
using System.Threading.Tasks;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// Proof for the player-side shader pipeline (bytecode -> Slang -> compiled on the player's machine): a shader
/// compiled at runtime from source held in a string, by mount code. If this file builds in the editor, s&amp;box's
/// code restrictions allow the call; running it shows the compile itself works. The shader is our own (a flat
/// colour), nothing of the game's.
/// </summary>
public static class ShaderProof
{
	const string Source = """
// HEADER: Description = "Catalyst mount runtime-compile proof";
#include "sbox/pass.slangh"
#include "sbox/common_features.slangh"

Mode( Forward );
Mode( Depth, S_MODE_DEPTH );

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
float3 g_vProofColor < Default3( 1, 0, 1 ); >;

#include "sbox/pixel.slangh"

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	Material m = Material::Init( i );
	m.Albedo = g_vProofColor;
	m.Emission = g_vProofColor * 0.5;
	m.Roughness = 0.5;
	m.Metalness = 0;
	m.AmbientOcclusion = 1;
	m.Opacity = 1;
	return ShadingModelStandard::Shade( i, m );
}
#endif
""";

	/// <summary>The material from the last successful run, for putting on something to look at.</summary>
	public static Material Material { get; private set; }
	public static string LastResult { get; private set; }

	public static async void Command() => Log.Info( $"Catalyst: shader proof: {await Run()}" );

	public static async Task<string> Run()
	{
		var started = RealTime.Now;
		try
		{
			var shader = await Shader.CompileAsync( "mec/runtime_proof", Source );
			if ( shader is null ) return LastResult = "CompileAsync returned null";
			var material = Material.Create( "catalyst_runtime_proof", shader );
			material.Set( "g_vProofColor", new Vector3( 1, 0, 1 ) );
			Material = material;
			return LastResult = $"compiled in {(RealTime.Now - started) * 1000:F0} ms: shader '{shader.ResourcePath}' valid {shader.IsValid}, material valid {material.IsValid}";
		}
		catch ( Exception ex )
		{
			return LastResult = $"failed after {(RealTime.Now - started) * 1000:F0} ms: {ex.GetType().Name}: {ex.Message}";
		}
	}
}
