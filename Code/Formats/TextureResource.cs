using System;
using System.IO;

namespace Frostbite3.Formats;

public enum TextureType : uint { Tex2D = 0, Cube = 1, Tex3D = 2, Tex2DArray = 3 }

/// <summary>
/// Catalyst's texture res (type 0x6BDE20BA), version 11 per resMeta: a header that names the chunk
/// holding the pixels. The chunk holds every mip, largest first, already block-compressed.
/// Layout follows Frosty's Texture.Read.
/// </summary>
public class TextureResource
{
	public uint Version;
	public TextureType Type;
	public int PixelFormat;      // the game's RenderFormat value; see TextureFormats
	public ushort Flags;
	public int Width, Height, Depth, SliceCount;
	public int MipCount, FirstMip;
	public Guid ChunkId;
	public uint[] MipSizes = new uint[15];
	public uint ChunkSize;
	public uint AssetNameHash;
	public string TextureGroup;

	/// <summary>
	/// The sheets of pictures the effects use (AtlasTextureAsset) have a header of their own, 32 bytes: a number, width and height, two more
	/// numbers, and where the picture is. It does not say how it is packed or how many sizes there are: by its length always BC3, down to
	/// blocks of four (measured 2026-12-17). As colours they are taken for sRGB like the others.
	/// </summary>
	static TextureResource Atlas( byte[] d )
	{
		var t = new TextureResource { Type = TextureType.Tex2D, PixelFormat = 61, Width = BitConverter.ToUInt16( d, 2 ), Height = BitConverter.ToUInt16( d, 4 ), Depth = 1, SliceCount = 1, ChunkId = new Guid( d.AsSpan( 16, 16 ) ), TextureGroup = "" };
		for ( int w = t.Width, h = t.Height; w >= 4 && h >= 4 && t.MipCount < 15; w /= 2, h /= 2 ) { t.MipSizes[t.MipCount++] = (uint)(w * h); t.ChunkSize += (uint)(w * h); }
		return t;
	}

	public static TextureResource Read( byte[] d, byte[] resMeta )
	{
		if ( d.Length == 32 ) return Atlas( d );
		var t = new TextureResource();
		int p = 0;
		t.Version = resMeta is { Length: >= 4 } ? BitConverter.ToUInt32( resMeta, 0 ) : 0;
		if ( t.Version == 0 ) { t.Version = BitConverter.ToUInt32( d, p ); p += 4; }
		if ( t.Version >= 11 ) p += 8; // compressed mip offsets
		t.Type = (TextureType)BitConverter.ToUInt32( d, p ); p += 4;
		t.PixelFormat = BitConverter.ToInt32( d, p ); p += 4;
		if ( t.Version >= 12 ) p += 4; // custom pool id
		if ( t.Version >= 11 ) { t.Flags = BitConverter.ToUInt16( d, p ); p += 2; }
		else { t.Flags = (ushort)BitConverter.ToUInt32( d, p ); p += 4; }
		t.Width = BitConverter.ToUInt16( d, p );
		t.Height = BitConverter.ToUInt16( d, p + 2 );
		t.Depth = BitConverter.ToUInt16( d, p + 4 );
		t.SliceCount = BitConverter.ToUInt16( d, p + 6 );
		p += 8;
		if ( t.Version <= 10 ) p += 2;
		t.MipCount = d[p];
		t.FirstMip = d[p + 1];
		p += 2;
		t.ChunkId = new Guid( d.AsSpan( p, 16 ) ); p += 16;
		for ( int i = 0; i < 15; i++ ) { t.MipSizes[i] = BitConverter.ToUInt32( d, p ); p += 4; }
		t.ChunkSize = BitConverter.ToUInt32( d, p ); p += 4;
		if ( t.Version >= 13 ) p += 16;
		t.AssetNameHash = BitConverter.ToUInt32( d, p ); p += 4;
		int end = Math.Min( d.Length, p + 16 );
		int nul = Array.IndexOf( d, (byte)0, p, end - p );
		t.TextureGroup = System.Text.Encoding.ASCII.GetString( d, p, (nul < 0 ? end : nul) - p );
		return t;
	}
}

/// <summary>A pixel format as DDS needs it.</summary>
public readonly record struct DxgiFormat( int Dxgi, string Name, bool Srgb, int BlockBytes, bool Compressed );

public static class TextureFormats
{
	// DXGI_FORMAT values
	const int R32G32B32A32_FLOAT = 2, R8G8B8A8_UNORM = 28, R8G8B8A8_SRGB = 29, R16G16_UNORM = 35, R8_UNORM = 61,
		BC1_UNORM = 71, BC1_SRGB = 72, BC3_UNORM = 77, BC3_SRGB = 78, BC4_UNORM = 80, BC5_UNORM = 83,
		BC7_UNORM = 98, BC7_SRGB = 99;

	/// <summary>
	/// Catalyst RenderFormat value → DXGI. Derived from data, not guessed: every texture's numeric
	/// format (res header) joined with the format name Frosty reports for the same texture. Covers
	/// all 13 formats the game uses; see Tools/Probe mode "texfmt".
	/// </summary>
	/// Measured 2026-12-14: one name per value across all 6,434 textures, no conflicts.
	public static DxgiFormat? FromRenderFormat( int renderFormat ) => renderFormat switch
	{
		6 => ByName( "R8_UNORM" ),
		18 => ByName( "R8G8B8A8_UNORM" ),
		20 => ByName( "R8G8B8A8_SRGB" ),
		36 => ByName( "R16G16_UNORM" ),
		51 => ByName( "R32G32B32A32_FLOAT" ),
		54 => ByName( "BC1_UNORM" ),
		55 => ByName( "BC1_SRGB" ),
		60 => ByName( "BC3_UNORM" ),
		61 => ByName( "BC3_SRGB" ),
		62 => ByName( "BC4_UNORM" ),
		63 => ByName( "BC5_UNORM" ),
		66 => ByName( "BC7_UNORM" ),
		67 => ByName( "BC7_SRGB" ),
		_ => null,
	};

	public static DxgiFormat ByName( string name ) => name switch
	{
		"BC1_UNORM" => new( BC1_UNORM, name, false, 8, true ),
		"BC1_SRGB" => new( BC1_SRGB, name, true, 8, true ),
		"BC3_UNORM" => new( BC3_UNORM, name, false, 16, true ),
		"BC3_SRGB" => new( BC3_SRGB, name, true, 16, true ),
		"BC4_UNORM" => new( BC4_UNORM, name, false, 8, true ),
		"BC5_UNORM" => new( BC5_UNORM, name, false, 16, true ),
		"BC7_UNORM" => new( BC7_UNORM, name, false, 16, true ),
		"BC7_SRGB" => new( BC7_SRGB, name, true, 16, true ),
		"R8_UNORM" => new( R8_UNORM, name, false, 1, false ),
		"R8G8B8A8_UNORM" => new( R8G8B8A8_UNORM, name, false, 4, false ),
		"R8G8B8A8_SRGB" => new( R8G8B8A8_SRGB, name, true, 4, false ),
		"R16G16_UNORM" => new( R16G16_UNORM, name, false, 4, false ),
		"R32G32B32A32_FLOAT" => new( R32G32B32A32_FLOAT, name, false, 16, false ),
		_ => throw new NotSupportedException( name ),
	};

	/// <summary>Bytes in one mip of one slice.</summary>
	public static int MipBytes( DxgiFormat f, int width, int height )
	{
		if ( f.Compressed )
			return Math.Max( 1, (width + 3) / 4 ) * Math.Max( 1, (height + 3) / 4 ) * f.BlockBytes;
		return width * height * f.BlockBytes;
	}

	/// <summary>
	/// A texture without its largest sizes, so that no side is longer than so many pixels; 0 for as it is. The smaller ones are the game's own, they are in
	/// the same chunk. What has only one size, and cubes and volumes, stay whole, and block-compressed ones keep to whole blocks.
	/// </summary>
	public static (TextureResource Header, byte[] Chunk) Smaller( TextureResource t, byte[] chunk, DxgiFormat f, int longest )
	{
		int slices = Math.Max( 1, t.Depth ), top = 0; long off = 0; if ( longest <= 0 || t.Type is not (TextureType.Tex2D or TextureType.Tex2DArray) ) return (t, chunk);
		while ( top < t.MipCount - 1 && Math.Max( t.Width >> top, t.Height >> top ) > longest )
		{
			int w = t.Width >> top + 1, h = t.Height >> top + 1; if ( w < 4 || h < 4 || f.Compressed && (w % 4 != 0 || h % 4 != 0) ) break;
			off += (long)MipBytes( f, t.Width >> top, t.Height >> top ) * (t.Type == TextureType.Tex2DArray ? slices : 1); top++;
		}
		if ( top == 0 || off >= chunk.Length ) return (t, chunk);
		var less = new TextureResource { Version = t.Version, Type = t.Type, PixelFormat = t.PixelFormat, Flags = t.Flags, Width = t.Width >> top, Height = t.Height >> top, Depth = t.Depth, SliceCount = t.SliceCount, MipCount = t.MipCount - top, FirstMip = t.FirstMip, ChunkId = t.ChunkId, ChunkSize = t.ChunkSize, AssetNameHash = t.AssetNameHash, TextureGroup = t.TextureGroup };
		for ( int i = 0; i + top < t.MipSizes.Length; i++ ) less.MipSizes[i] = t.MipSizes[i + top];
		return (less, chunk[(int)off..]);
	}

	/// <summary>
	/// A 2D array's chunk in the order s&amp;box's Texture builder takes (as its own DDS loader feeds it):
	/// smallest mip first, each mip holding every slice in order. Frostbite stores arrays mip-major from
	/// the largest mip (all slices of mip 0, then all of mip 1 - Frosty's TextureExporter reads them that
	/// way), so this only reverses the mip order.
	/// </summary>
	public static byte[] ToSboxArray( TextureResource t, byte[] chunk, DxgiFormat f, out int slices, out int mips )
	{
		slices = Math.Max( 1, t.Depth );
		mips = Math.Max( 1, t.MipCount );
		var sizes = new int[mips];
		long total = 0;
		for ( int m = 0; m < mips; m++ )
		{
			sizes[m] = MipBytes( f, Math.Max( 1, t.Width >> m ), Math.Max( 1, t.Height >> m ) ) * slices;
			total += sizes[m];
		}
		if ( chunk.Length < total )
			throw new InvalidDataException( $"array chunk {chunk.Length} bytes < {total} for {t.Width}x{t.Height}x{slices} {f.Name} x{mips} mips" );

		var data = new byte[total];
		long src = 0;
		for ( int m = 0; m < mips; m++ )
		{
			long dst = total - src - sizes[m];   // mip 0 ends up last
			Buffer.BlockCopy( chunk, (int)src, data, (int)dst, sizes[m] );
			src += sizes[m];
		}
		return data;
	}

	/// <summary>
	/// Wrap a texture's chunk in a DDS (DX10 header) for TextureLoader.FromDds. 2D textures keep
	/// their whole mip chain (verified: chunk == full chain for every sampled 2D texture). Arrays,
	/// cubes and volumes keep only slice 0's top mip: it sits at offset 0 whichever way the chunk
	/// orders slices and mips, and that order is not verified yet.
	/// </summary>
	public static byte[] ToDds( TextureResource t, byte[] chunk, DxgiFormat f )
	{
		int width = t.Width, height = t.Height, mips = t.Type == TextureType.Tex2D ? t.MipCount : 1;
		long needed = 0;
		for ( int m = 0; m < mips; m++ ) needed += MipBytes( f, Math.Max( 1, width >> m ), Math.Max( 1, height >> m ) );
		if ( chunk.Length < needed )
			throw new InvalidDataException( $"texture chunk {chunk.Length} bytes < {needed} for {width}x{height} {f.Name} x{mips} mips" );

		var ms = new MemoryStream();
		var w = new BinaryWriter( ms );
		w.Write( 0x20534444u ); // "DDS "
		w.Write( 124u );
		uint flags = 0x1 | 0x2 | 0x4 | 0x1000 | 0x20000 | (f.Compressed ? 0x80000u : 0x8u);
		w.Write( flags );
		w.Write( (uint)height );
		w.Write( (uint)width );
		w.Write( (uint)(f.Compressed ? MipBytes( f, width, height ) : width * f.BlockBytes) );
		w.Write( 0u ); // depth
		w.Write( (uint)mips );
		for ( int i = 0; i < 11; i++ ) w.Write( 0u );
		// pixel format: FourCC "DX10"
		w.Write( 32u ); w.Write( 0x4u ); w.Write( 0x30315844u );
		w.Write( 0u ); w.Write( 0u ); w.Write( 0u ); w.Write( 0u ); w.Write( 0u );
		w.Write( 0x1000u | 0x400000u ); // caps: texture | mipmap
		w.Write( 0u ); w.Write( 0u ); w.Write( 0u ); w.Write( 0u );
		// DX10 header
		w.Write( (uint)f.Dxgi );
		w.Write( 3u ); // TEXTURE2D
		w.Write( 0u );
		w.Write( 1u ); // array size
		w.Write( 0u );
		w.Write( chunk, 0, (int)needed );
		return ms.ToArray();
	}
}
