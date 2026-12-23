using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// What a material does to light as a whole: the share of each colour it returns, and what it gives off itself. For the
/// indirect light, which sees a wall as a few patches metres across. The game works these out from each shader's own
/// graph; this reads the parameters nearly all of them share, so a material that tints itself some other way comes out plain.
/// </summary>
public sealed class SurfaceColours
{
	/// <summary>One material's share: linear, albedo 0..1; emission in the game's units; windows: emission of lit rooms, before the time of day's share of lit windows.</summary>
	public readonly record struct Colour( Vector3 Albedo, Vector3 Emission, Vector3 Windows );

	/// <summary>Without any colour of its own: a mid grey.</summary>
	public static readonly Vector3 Plain = new( 0.45f );

	readonly FrostbiteFileSystem fs;
	readonly Dictionary<string, Vector3?> averages = new( StringComparer.OrdinalIgnoreCase );

	public SurfaceColours( FrostbiteFileSystem fs ) => this.fs = fs;

	public Colour Of( SectionMaterial m )
	{
		if ( m is null ) return new Colour( Plain, default, default );
		string shader = m.ShaderName is null ? "" : m.ShaderName[(m.ShaderName.LastIndexOf( '/' ) + 1)..];

		var albedo = Plain; var picture = Vector3.One;
		var texture = m.Diffuse ?? m.AllTextures.FirstOrDefault( t => t.Parameter.Contains( "Diffuse", StringComparison.OrdinalIgnoreCase ) ).Texture;
		if ( texture is not null && Average( texture ) is { } average ) albedo = picture = average;
		else if ( m.DiffuseColor is not null ) albedo = Vector3.One;
		var paint = m.DiffuseColor is { Length: >= 3 } c ? new Vector3( c[0], c[1], c[2] ) : Vector3.One;
		albedo *= paint;
		// glass passes light on rather than returning it
		if ( shader.Contains( "glass", StringComparison.OrdinalIgnoreCase ) ) albedo = new Vector3( 0.08f );

		var emission = Vector3.Zero;
		float F( string name, float fallback ) => m.Vectors.GetValueOrDefault( name ) is { Length: > 0 } v ? v[0] : fallback;
		float intensity = F( "EmissiveIntensity", shader.Contains( "emissive", StringComparison.OrdinalIgnoreCase ) ? 1 : 0 );
		if ( intensity > 0 && !(m.Bools.TryGetValue( "UseEmissiveTexture", out bool use ) && !use && !m.Vectors.ContainsKey( "EmissiveColor" )) )
		{
			emission = new Vector3( intensity );
			if ( m.Vectors.GetValueOrDefault( "EmissiveColor" ) is { Length: >= 3 } e ) emission *= new Vector3( e[0], e[1], e[2] );
			if ( m.AllTextures.FirstOrDefault( t => t.Parameter.StartsWith( "Emissive", StringComparison.Ordinal ) ).Texture is { } map && Average( map ) is { } glow ) emission *= glow;
			// As drawn: this family's glow is tinted by its diffuse picture, and an opaque surface's glow then shows through its
			// own colour, for the game's lighting multiplies glow and light map alike by it (LiftContext.GlowAsDrawn).
			if ( shader.StartsWith( "ss_object_emissive", StringComparison.OrdinalIgnoreCase ) ) emission *= picture;
			if ( !shader.Contains( "transparent", StringComparison.OrdinalIgnoreCase ) ) emission *= albedo;
		}

		// The building family's windows: rooms lit behind a window mask, seen through glass painted 0.000795. Worked out with the
		// shader's own formula over its room, blind and lamp colour pictures: 0.1 for a lamp of 22 at middle distance, times the
		// lamp colours' mean and the 0.4 of a facade that is window. The share of windows lit comes in with the hour.
		var windows = shader.StartsWith( "ss_buildingarray", StringComparison.OrdinalIgnoreCase )
			? paint * new Vector3( 0.57f, 0.72f, 0.63f ) * (F( "_LightEmissiveIntensity", 50 ) * 0.1f / 22 * 0.4f) : Vector3.Zero;
		return new Colour( Vector3.Clamp( albedo, Vector3.Zero, new Vector3( 0.9f ) ), emission, windows );
	}

	/// <summary>A texture's mean colour, linear, from its smallest mip levels; arrays: over all slices. Null where it cannot be read.</summary>
	public Vector3? Average( string texture )
	{
		lock ( averages ) if ( averages.TryGetValue( texture, out var known ) ) return known;
		Vector3? result = null;
		try
		{
			if ( fs.Res.TryGetValue( texture, out var res ) )
			{
				var t = TextureResource.Read( fs.Read( res ), res.ResMeta );
				if ( TextureFormats.FromRenderFormat( t.PixelFormat ) is { Compressed: true } f && fs.Chunks.TryGetValue( t.ChunkId, out var chunk ) )
					result = Average( t, f, fs.Read( chunk ) );
			}
		}
		catch ( Exception ) { }   // an odd texture leaves its material plain
		lock ( averages ) averages[texture] = result;
		return result;
	}

	static Vector3? Average( TextureResource t, DxgiFormat f, byte[] d )
	{
		// the whole mip chain, largest first, every slice of a level together: take the first level of 16 texels or fewer
		int slices = t.Type == TextureType.Tex2D ? 1 : Math.Max( 1, (int)t.Depth ), at = 0, size = 0;
		for ( int m = 0; m < Math.Max( 1, t.MipCount ); m++ )
		{
			int w = Math.Max( 1, t.Width >> m ), h = Math.Max( 1, t.Height >> m );
			int next = TextureFormats.MipBytes( f, w, h ) * slices;
			at += size; size = next;
			if ( Math.Max( w, h ) <= 16 ) break;
		}
		if ( at + size > d.Length ) return null;
		var sum = Vector3.Zero; int n = 0;
		for ( int o = at; o + f.BlockBytes <= at + size; o += f.BlockBytes, n++ )
			sum += f.Name.StartsWith( "BC7" ) ? Bc7( d, o, f.Srgb ) : f.Name.StartsWith( "BC4" ) ? new Vector3( (d[o] + d[o + 1]) / 510f ) : Bc1( d, f.BlockBytes == 16 ? o + 8 : o, f.Srgb );
		return n > 0 ? sum / n : null;
	}

	static float Linear( float c, bool srgb ) => !srgb ? c : c <= 0.04045f ? c / 12.92f : MathF.Pow( (c + 0.055f) / 1.055f, 2.4f );

	static Vector3 Bc1( byte[] d, int o, bool srgb )
	{
		int c0 = d[o] | d[o + 1] << 8, c1 = d[o + 2] | d[o + 3] << 8;
		Vector3 E( int c ) => new( Linear( (c >> 11) / 31f, srgb ), Linear( (c >> 5 & 63) / 63f, srgb ), Linear( (c & 31) / 31f, srgb ) );
		Vector3 a = E( c0 ), b = E( c1 ), sum = Vector3.Zero;
		uint ix = BitConverter.ToUInt32( d, o + 4 );
		for ( int i = 0; i < 16; i++, ix >>= 2 )
			sum += (ix & 3) switch { 0 => a, 1 => b, 2 => c0 > c1 ? Vector3.Lerp( a, b, 1 / 3f ) : (a + b) / 2, _ => c0 > c1 ? Vector3.Lerp( a, b, 2 / 3f ) : Vector3.Zero };
		return sum / 16;
	}

	// subsets, partition bits, rotation bits, index selection bits, colour bits, alpha bits, a p-bit per endpoint, a p-bit per subset
	static readonly int[][] Bc7Modes =
	{
		new[] { 3, 4, 0, 0, 4, 0, 1, 0 }, new[] { 2, 6, 0, 0, 6, 0, 0, 1 }, new[] { 3, 6, 0, 0, 5, 0, 0, 0 }, new[] { 2, 6, 0, 0, 7, 0, 1, 0 },
		new[] { 1, 0, 2, 1, 5, 6, 0, 0 }, new[] { 1, 0, 2, 0, 7, 8, 0, 0 }, new[] { 1, 0, 0, 0, 7, 7, 1, 0 }, new[] { 2, 6, 0, 0, 5, 5, 1, 0 },
	};

	/// <summary>A BC7 block's mean, taken as the mean of its endpoints: close enough for a whole texture's colour, without the index tables.</summary>
	static Vector3 Bc7( byte[] d, int o, bool srgb )
	{
		int mode = 0; while ( mode < 8 && (d[o] >> mode & 1) == 0 ) mode++;
		if ( mode > 7 ) return Vector3.Zero;
		var m = Bc7Modes[mode]; int bit = mode + 1;
		int Bits( int n ) { int v = 0; for ( int i = 0; i < n; i++, bit++ ) v |= (d[o + bit / 8] >> bit % 8 & 1) << i; return v; }
		Bits( m[1] ); int rotation = Bits( m[2] ); Bits( m[3] );
		int ends = 2 * m[0]; var v = new int[4][];
		for ( int c = 0; c < 4; c++ ) { v[c] = new int[ends]; for ( int e = 0; e < ends; e++ ) v[c][e] = Bits( c < 3 ? m[4] : m[5] ); }
		var p = new int[ends];
		if ( m[6] > 0 ) for ( int e = 0; e < ends; e++ ) p[e] = Bits( 1 );
		if ( m[7] > 0 ) for ( int s = 0; s < m[0]; s++ ) p[2 * s] = p[2 * s + 1] = Bits( 1 );
		bool hasP = m[6] + m[7] > 0;
		float Value( int c, int e )
		{
			int bits = c < 3 ? m[4] : m[5];
			if ( bits == 0 ) return 1;
			int x = v[c][e]; if ( hasP ) { x = x << 1 | p[e]; bits++; }
			return x / (float)((1 << bits) - 1);
		}
		var sum = Vector3.Zero;
		for ( int e = 0; e < ends; e++ )
		{
			// a rotated block keeps one colour channel where its alpha would be
			float R( int c ) => Linear( Value( rotation == c + 1 ? 3 : c, e ), srgb );
			sum += new Vector3( R( 0 ), R( 1 ), R( 2 ) );
		}
		return sum / ends;
	}
}
