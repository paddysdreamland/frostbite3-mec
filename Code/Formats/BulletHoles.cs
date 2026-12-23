using System;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>A hole a bullet leaves behind (DecalTemplateData): how large it is, what it looks like, and how it glows at first.</summary>
public sealed class BulletHole
{
	/// <summary>Metres across, and how much more or less it can be.</summary>
	public float Size, SizeSpread;
	/// <summary>Its colour and how much of the wall it covers, and where it glows: red, green, blue, share, a byte each.</summary>
	public byte[] Colour, Glow; public int Width, GlowWidth;
	public byte[] Normal; public int NormalWidth;
	/// <summary>How bright the glow is at first, and how many seconds it needs to cool down, evenly.</summary>
	public Vector3 GlowColour; public float GlowFor, Bright;

	public static BulletHole Read( FrostbiteFileSystem fs, string decal )
	{
		if ( fs.ReadEbx( decal )?.Root is not { } d || d["Shader"] is not EbxObject look ) return null; string Named( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		string Picture( string of ) => Named( look.List( "TextureParameters" ).OfType<EbxObject>().FirstOrDefault( p => p["ParameterName"]?.ToString() == of )?["Value"] ); string shader = Named( look["Shader"] ) ?? "";
		var h = new BulletHole { Size = d.Get<float>( "Size" ), SizeSpread = d.Get<float>( "RandomSize" ) }; if ( Picture( "Normal" ) is { } bumps && Pixels( fs, bumps, 256 ) is { } rough ) (h.Normal, h.NormalWidth) = rough;
		// each of the shaders has its own time written into it, and the one for what is neither metal nor concrete takes the blue of its picture for how much it covers
		bool common = shader.EndsWith( "_default" ); h.GlowFor = common ? 2 : shader.EndsWith( "_metal" ) ? 1 : shader.EndsWith( "_concrete" ) ? 0.5f : 0;
		if ( look.List( "VectorParameters" ).OfType<EbxObject>().FirstOrDefault( p => p["ParameterName"]?.ToString() == "GlowColor" )?["Value"] is EbxObject c ) h.GlowColour = new( c.Get<float>( "x" ), c.Get<float>( "y" ), c.Get<float>( "z" ) );
		// s&box takes what a decal is given as it is, without undoing the curve pictures are stored with
		static byte Line( int v ) => (byte)(MathF.Pow( v / 255f, 2.2f ) * 255 + 0.5f);
		if ( Picture( "Diffuse" ) is { } colour && Pixels( fs, colour, 256 ) is { } own ) { (h.Colour, h.Width) = own; if ( common ) for ( int i = 0; i < h.Colour.Length; i += 4 ) h.Colour[i + 3] = h.Colour[i + 2]; for ( int i = 0; i < h.Colour.Length; i += 4 ) (h.Colour[i], h.Colour[i + 1], h.Colour[i + 2]) = (Line( h.Colour[i] ), Line( h.Colour[i + 1] ), Line( h.Colour[i + 2] )); }
		float most = h.Bright = MathF.Max( MathF.Max( h.GlowColour.X, h.GlowColour.Y ), MathF.Max( h.GlowColour.Z, 0.001f ) );
		if ( h.GlowFor > 0 && Picture( "Glow" ) is { } glow && Pixels( fs, glow, 128 ) is { } lit ) { (h.Glow, h.GlowWidth) = lit; for ( int i = 0; i < h.Glow.Length; i += 4 ) (h.Glow[i], h.Glow[i + 1], h.Glow[i + 2]) = ((byte)(h.Glow[i + 3] * h.GlowColour.X / most), (byte)(h.Glow[i + 3] * h.GlowColour.Y / most), (byte)(h.Glow[i + 3] * h.GlowColour.Z / most)); }
		return h.Colour is null ? null : h;
	}

	/// <summary>A small square picture of BC1, BC3 or, for bumps, BC5, unpacked, no larger than asked for.</summary>
	static (byte[], int)? Pixels( FrostbiteFileSystem fs, string texture, int most )
	{
		if ( !fs.Res.TryGetValue( texture, out var res ) ) return null; var t = TextureResource.Read( fs.Read( res ), res.ResMeta ); if ( TextureFormats.FromRenderFormat( t.PixelFormat ) is not { } f || !(f.Name.StartsWith( "BC1" ) || f.Name.StartsWith( "BC3" ) || f.Name.StartsWith( "BC5" )) || !fs.Chunks.TryGetValue( t.ChunkId, out var chunk ) || t.Width != t.Height ) return null;
		var d = fs.Read( chunk ); int at = 0, w = t.Width; while ( w > most && w > 4 ) { at += TextureFormats.MipBytes( f, w, w ); w /= 2; } if ( at + TextureFormats.MipBytes( f, w, w ) > d.Length ) return null;
		if ( f.Name.StartsWith( "BC5" ) ) return (Bumps( d, at, w ), w);
		var o = new byte[w * w * 4]; bool three = f.BlockBytes == 16; Span<int> share = stackalloc int[8]; Span<(int R, int G, int B, int A)> ends = stackalloc (int, int, int, int)[4];
		for ( int by = 0; by < w; by += 4 ) for ( int bx = 0; bx < w; bx += 4, at += f.BlockBytes )
		{
			int q = at; ulong which = 0;
			if ( three ) { int a = d[q], b = d[q + 1]; (share[0], share[1]) = (a, b); for ( int i = 2; i < 8; i++ ) share[i] = a > b ? ((8 - i) * a + (i - 1) * b) / 7 : i < 6 ? ((6 - i) * a + (i - 1) * b) / 5 : i == 6 ? 0 : 255; for ( int i = 0; i < 6; i++ ) which |= (ulong)d[q + 2 + i] << 8 * i; q += 8; }
			int c0 = d[q] | d[q + 1] << 8, c1 = d[q + 2] | d[q + 3] << 8; (int, int, int, int) E( int c ) => ((c >> 11) * 255 / 31, (c >> 5 & 63) * 255 / 63, (c & 31) * 255 / 31, 255); (ends[0], ends[1]) = (E( c0 ), E( c1 )); var (e, g) = (ends[0], ends[1]); bool four = three || c0 > c1;
			ends[2] = four ? ((2 * e.R + g.R) / 3, (2 * e.G + g.G) / 3, (2 * e.B + g.B) / 3, 255) : ((e.R + g.R) / 2, (e.G + g.G) / 2, (e.B + g.B) / 2, 255); ends[3] = four ? ((e.R + 2 * g.R) / 3, (e.G + 2 * g.G) / 3, (e.B + 2 * g.B) / 3, 255) : (0, 0, 0, 0);
			uint ix = BitConverter.ToUInt32( d, q + 4 ); for ( int i = 0; i < 16; i++, ix >>= 2, which >>= 3 ) { int x = bx + i % 4, y = by + i / 4; var p = ends[(int)(ix & 3)]; int to = (y * w + x) * 4; (o[to], o[to + 1], o[to + 2], o[to + 3]) = ((byte)p.R, (byte)p.G, (byte)p.B, (byte)(three ? share[(int)(which & 7)] : p.A)); }
		}
		return (o, w);
	}

	/// <summary>Two channels of a direction, and the third that goes with them.</summary>
	static byte[] Bumps( byte[] d, int at, int w )
	{
		var o = new byte[w * w * 4]; Span<int> share = stackalloc int[8];
		for ( int by = 0; by < w; by += 4 ) for ( int bx = 0; bx < w; bx += 4 ) for ( int c = 0; c < 2; c++, at += 8 )
		{
			int a = d[at], b = d[at + 1]; (share[0], share[1]) = (a, b); for ( int i = 2; i < 8; i++ ) share[i] = a > b ? ((8 - i) * a + (i - 1) * b) / 7 : i < 6 ? ((6 - i) * a + (i - 1) * b) / 5 : i == 6 ? 0 : 255; ulong which = 0; for ( int i = 0; i < 6; i++ ) which |= (ulong)d[at + 2 + i] << 8 * i;
			for ( int i = 0; i < 16; i++, which >>= 3 ) o[((by + i / 4) * w + bx + i % 4) * 4 + c] = (byte)share[(int)(which & 7)];
		}
		for ( int i = 0; i < o.Length; i += 4 ) { float x = o[i] / 127.5f - 1, y = o[i + 1] / 127.5f - 1; o[i + 2] = (byte)(MathF.Sqrt( MathF.Max( 1 - x * x - y * y, 0 ) ) * 127.5f + 127.5f); o[i + 3] = 255; }
		return o;
	}
}
