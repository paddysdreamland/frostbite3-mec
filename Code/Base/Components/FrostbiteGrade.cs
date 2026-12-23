using System;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Rendering;

namespace Frostbite3.Base;

/// <summary>
/// Catalyst's bloom, vignette, tone curve, colour cubes and lens reflections on a camera: see mec/grade.shader and, for the
/// bloom, which draws bright things out sideways, mec/bloom_cs.shader. The cubes are 32x32x32 tables from
/// display colour to display colour, one per time of day, and <see cref="CatalystLevel"/> says how much of which.
/// </summary>
[Hide]
[Alias( "Catalyst.CatalystGrade", "Frostbite3.MirrorsEdgeCatalyst.CatalystGrade" )]
public sealed class FrostbiteGrade : BasePostProcess
{
	public const string Shader = "shaders/mec/grade.shader", BloomShader = "shaders/mec/bloom_cs";
	const int Slots = 4;

	static Material material; static ComputeShader blur;
	readonly CommandList pass = new( "Catalyst Grade" );
	static readonly string[] slotNames = { "Cube0", "Cube1", "Cube2", "Cube3" };

	public override void Render()
	{
		if ( Scene.GetAllComponents<FrostbiteLevel>().FirstOrDefault()?.GradeNow is not { } g ) return;
		material ??= Material.FromShader( Shader );
		if ( !material.IsValid() ) return;

		Attributes.Set( "CatalystCurve", g.Curve ? 1f : 0f );
		Attributes.Set( "CurveInOut", g.InOut ); Attributes.Set( "CurveLevel", g.Level );
		Attributes.Set( "VignetteScale", g.VignetteScale ); Attributes.Set( "VignetteExponent", g.VignetteExponent );
		Attributes.Set( "VignetteOpacity", g.VignetteOpacity );
		Attributes.Set( "GradeBrightness", g.Brightness ); Attributes.Set( "GradeContrast", g.Contrast ); Attributes.Set( "GradeSaturation", g.Saturation );

		var shares = new float[Slots];
		for ( int i = 0; i < Slots; i++ )
		{
			bool used = i < g.Cubes.Count;
			Attributes.Set( slotNames[i], used ? g.Cubes[i].Cube : Empty );
			if ( used ) shares[i] = g.Cubes[i].Share;
		}
		Attributes.Set( "CubeShares", new Vector4( shares[0], shares[1], shares[2], shares[3] ) );

		pass.Reset();
		var frame = pass.Attributes.GrabFrameTexture( "ColorBuffer" );
		Attributes.Set( "BloomScale", Vector3.Zero );
		if ( g.Bloom is { } bloom ) Glow( bloom, frame );
		pass.Blit( material, Attributes );
		// ahead of the engine's own curve, which is at 0 in this stage and linear while this is on
		InsertCommandList( pass, Stage.Tonemapping, -100, "Catalyst Grade" );
	}

	static readonly string[] levels = { "CatalystBloom1", "CatalystBloom2", "CatalystBloom3", "CatalystBloom4", "CatalystBloom5" }, levelNames = { "BloomLevel1", "BloomLevel2", "BloomLevel3", "BloomLevel4", "BloomLevel5" }, weightNames = { "BloomWeight1", "BloomWeight2", "BloomWeight3", "BloomWeight4", "BloomWeight5" };

	/// <summary>The bloom's picture, into the pass, and what the grading shader needs to lay it on.</summary>
	void Glow( BloomValues b, RenderTargetHandle frame )
	{
		var screen = Camera.ScreenRect.Size; int wide = (int)screen.x / 4, high = (int)screen.y / 4; if ( wide < 64 || high < 8 ) return;
		blur ??= new ComputeShader( BloomShader );
		var list = pass; const ImageFormat format = ImageFormat.RGBA16161616F;
		void Step( RenderTargetHandle to, int stage )
		{
			list.ResourceBarrierTransition( to, ResourceState.UnorderedAccess );
			list.Attributes.Set( "BloomTarget", to.ColorTexture ); list.Attributes.SetCombo( "D_PASS", stage );
			list.DispatchCompute( blur, to.Size );
			list.ResourceBarrierTransition( to, stage == 3 ? ResourceState.PixelShaderResource : ResourceState.NonPixelShaderResource );
		}
		list.Attributes.Set( "BloomClamp", b.Clamp );

		// a quarter of the frame; the first level halves both ways, the others the width alone
		RenderTargetHandle Picture( string name, int w, int h ) => list.GetRenderTarget( name, Math.Max( w, 1 ), Math.Max( h, 1 ), format, ImageFormat.None );
		var quarter = Picture( "CatalystBloomQuarter", wide, high );
		list.Attributes.Set( "BloomSource", frame.ColorTexture ); Step( quarter, 0 );
		var aside = Picture( "CatalystBloomAside", wide / 2, high );
		list.Attributes.Set( "BloomSource", quarter.ColorTexture ); Step( aside, 1 );
		var last = Picture( levels[0], wide / 2, high / 2 );
		list.Attributes.Set( "BloomSource", aside.ColorTexture ); Step( last, 2 );
		list.Attributes.Set( "BloomLevel1", last.ColorTexture );
		for ( int i = 1; i < levels.Length; i++ )
		{
			var next = Picture( levels[i], wide >> i + 1, high / 2 );
			list.Attributes.Set( "BloomSource", last.ColorTexture ); Step( next, 1 );
			list.Attributes.Set( levelNames[i], next.ColorTexture ); last = next;
		}
		for ( int i = 0; i < levels.Length; i++ ) list.Attributes.Set( weightNames[i], b.Weights[i] );
		var sum = Picture( "CatalystBloomSum", wide / 2, high / 2 );
		Step( sum, 3 );
		list.Attributes.Set( "BloomPicture", sum.ColorTexture );

		Attributes.Set( "BloomScale", b.Scale ); Attributes.Set( "BloomKeeps", b.Keeps );
		Attributes.Set( "LensDirt", b.Dirt ?? Texture.Black ); Attributes.Set( "LensDirtFactor", b.DirtFactor ); Attributes.Set( "LensDirtBias", b.DirtBias ); Attributes.Set( "LensDirtExponent", b.DirtExponent );
		for ( int i = 0; i < 2; i++ ) { Attributes.Set( "ReflectionInner" + i, b.Reflections[i].Inner ); Attributes.Set( "ReflectionOuter" + i, b.Reflections[i].Outer ); Attributes.Set( "ReflectionShape" + i, b.Reflections[i].Shape ); }
		Attributes.Set( "ReflectionOpacity", new Vector2( b.Reflections[0].Opacity, b.Reflections[1].Opacity ) );
	}

	static Texture empty;
	static Texture Empty => empty.IsValid() ? empty : empty = Texture.CreateVolume( 1, 1, 1, ImageFormat.RGBA8888 ).WithName( "catalyst_no_cube" ).WithData( new byte[4] ).Finish();

	/// <summary>A colour cube of the game. Null when it is something else.</summary>
	internal static Texture ReadCube( FrostbiteFileSystem fs, string name )
	{
		if ( !fs.Res.TryGetValue( name, out var res ) ) return null;
		var t = TextureResource.Read( fs.Read( res ), res.ResMeta );
		if ( t.Type != TextureType.Tex3D || TextureFormats.FromRenderFormat( t.PixelFormat ) is not { Name: "R8G8B8A8_UNORM" } || !fs.Chunks.TryGetValue( t.ChunkId, out var chunk ) ) return null;
		var data = fs.Read( chunk );
		return data.Length < t.Width * t.Height * t.Depth * 4 ? null : Texture.CreateVolume( t.Width, t.Height, t.Depth, ImageFormat.RGBA8888 ).WithName( name ).WithData( data ).Finish();
	}
}

/// <summary>What the grading pass needs for this moment.</summary>
sealed class GradeValues
{
	public bool Curve;
	/// <summary>BlackIn, WhiteIn, BlackOut, WhiteOut; WhiteLevel, WhiteClip.</summary>
	public Vector4 InOut; public Vector2 Level;
	/// <summary>Null for none.</summary>
	public BloomValues Bloom;
	public Vector2 VignetteScale = 2; public float VignetteExponent = 1, VignetteOpacity;
	public Vector3 Brightness = 1, Contrast = 1, Saturation = 1;
	public List<(Texture Cube, float Share)> Cubes = new();
}

/// <summary>The bloom at this moment, and the reflections it makes in the lens.</summary>
sealed class BloomValues
{
	/// <summary>Weight times colour of the five Gaussians.</summary>
	public Vector3[] Weights = new Vector3[5]; public Vector3 Scale; public float Clamp = 65504, Keeps = 1;
	public Texture Dirt; public Vector3 DirtFactor, DirtBias = 1, DirtExponent = 1;
	/// <summary>Colours with MixStart and MixStop; InputScale, InputExponent, Scale (below 0 when turned over), DistortionFactor; MaxOpacity.</summary>
	public (Vector4 Inner, Vector4 Outer, Vector4 Shape, float Opacity)[] Reflections = new (Vector4, Vector4, Vector4, float)[2];
}
