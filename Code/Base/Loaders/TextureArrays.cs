using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// The game's texture arrays as s&amp;box arrays, for the lifted shaders: every slice and mip straight from the install,
/// block-compressed as the game stores them. A material can't hold a Texture2DArray, so the shader gets a bindless index
/// (Texture.Index), and whether the texels are sRGB, which a texture made at runtime has no view for.
/// </summary>
static class TextureArrays
{
	// A bindless index keeps nothing alive, and a freed array behind a live material is a lost GPU device. So every material
	// holds its arrays here for exactly as long as it exists, and the cache only finds the ones still held: a table that
	// held them itself kept 2 GB of every city ever visited.
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Material, Texture[]> holders = new();
	static readonly Dictionary<string, (WeakReference<Texture> Texture, bool Srgb)> cache = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Tie textures a material reaches by index to the material's own lifetime.</summary>
	public static void KeepAlive( Material material, IEnumerable<Texture> textures ) => holders.AddOrUpdate( material, textures.Where( t => t.IsValid() ).Distinct().ToArray() );

	/// <summary>An array's data as s&amp;box takes it. Any thread can read it.</summary>
	internal sealed record Raw( byte[] Data, int Width, int Height, DxgiFormat Format, int Slices, int Mips );
	internal static Raw Read( GameMount mount, string asset, int longest )
	{
		var (data, header, format, slices, mips) = mount.Frostbite.ReadTextureArray( asset, longest );
		// One slice alone would get a plain 2D view, which an array lookup must not read: give it a twin.
		if ( slices == 1 ) { data = Twice( data, format, header.Width, header.Height, mips ); slices = 2; }
		return new( data, header.Width, header.Height, format, slices, mips );
	}
	/// <summary>What <see cref="TextureReads"/> calls an array.</summary>
	internal static string ReadKey( string asset ) => "array|" + asset;
	/// <summary>Whether Load has nothing to read: it is in memory, or could not be built.</summary>
	internal static bool Has( string asset ) { lock ( cache ) return cache.TryGetValue( asset, out var known ) && (known.Texture is null || known.Texture.TryGetTarget( out _ )); }

	public static (Texture Texture, bool Srgb) Load( GameMount mount, string asset )
	{
		lock ( cache )
		{
			if ( cache.TryGetValue( asset, out var known ) && (known.Texture is null || known.Texture.TryGetTarget( out _ )) )
				return known.Texture is not null && known.Texture.TryGetTarget( out var live ) ? (live, known.Srgb) : default;   // null: it could not be built
			(Texture Texture, bool Srgb) result = (null, false);
			try
			{
				var (data, width, height, format, slices, mips) = TextureReads.Of<Raw>( ReadKey( asset ) ) ?? Read( mount, asset, TextureAssetLoader.Longest );
				var texture = Texture.CreateArray( width, height, slices, ToImageFormat( format ) ).WithData( data ).WithMips( mips ).WithStaticUsage().Finish();
				if ( !texture.IsValid() ) Log.Warning( $"Catalyst: texture array {asset} ({format.Name} {width}x{height}x{slices}, {mips} mips) did not build" );
				else result = (texture, format.Srgb);
			}
			catch ( Exception ex ) { Log.Warning( $"Catalyst: texture array {asset}: {ex.Message}" ); }
			cache[asset] = (result.Texture is null ? null : new( result.Texture ), result.Srgb);
			return result;
		}
	}

	/// <summary>The s&amp;box format a game texture's pixels go in unchanged; sRGB travels apart (see above).</summary>
	internal static ImageFormat ToImageFormat( DxgiFormat f ) => f.Dxgi switch
	{
		71 or 72 => ImageFormat.DXT1,
		74 or 75 => ImageFormat.DXT3,
		77 or 78 => ImageFormat.DXT5,
		80 => ImageFormat.ATI1N,
		83 => ImageFormat.ATI2N,
		98 or 99 => ImageFormat.BC7,
		28 or 29 => ImageFormat.RGBA8888,
		61 => ImageFormat.I8,
		_ => throw new NotSupportedException( $"no s&box format for {f.Name}" ),
	};

	/// <summary>A single slice repeated as two, in ReadTextureArray's order: smallest mip first, the slices of a mip together.</summary>
	static byte[] Twice( byte[] data, DxgiFormat format, int width, int height, int mips )
	{
		var result = new byte[data.Length * 2];
		int src = 0, dst = 0;
		for ( int m = mips - 1; m >= 0; m-- )
		{
			int size = (int)TextureFormats.MipBytes( format, Math.Max( 1, width >> m ), Math.Max( 1, height >> m ) );
			Buffer.BlockCopy( data, src, result, dst, size ); Buffer.BlockCopy( data, src, result, dst + size, size );
			src += size; dst += size * 2;
		}
		return result;
	}
}
