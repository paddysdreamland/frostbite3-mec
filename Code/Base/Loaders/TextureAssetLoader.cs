using System;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.Base;

/// <summary>
/// A Catalyst TextureAsset as an s&amp;box texture. The game already stores block-compressed mips, so
/// the chunk is wrapped in a DDS header and handed to the engine untouched: no decode, no
/// recompression. Loaded as mount://mec/&lt;texture asset&gt;.vtex.
/// </summary>
public class TextureAssetLoader( string textureAsset ) : ResourceLoader<GameMount>
{
	const int R8 = 61, Rgba8Srgb = 29;   // DXGI_FORMAT_R8_UNORM, DXGI_FORMAT_R8G8B8A8_UNORM_SRGB

	protected override object Load() => Make( Host, textureAsset );

	public static int LongestWanted { get; set; } = 0;

	/// <summary>
	/// The longest side a texture may have in pixels, 0 for any. s&amp;box's Texture Detail leaves the largest sizes of its own textures out, but only of those it streams
	/// from its own files: one that a mount hands over is taken as it is. So the mount does the same by the same numbers (core/cfg/quality_profiles.json: low
	/// 1024, medium 2048, high 4096). That limit itself cannot be read from here, but the filtering that is set along with it can: 4, 8 and 16 (ours).
	/// </summary>
	internal static int Longest => LongestWanted > 0 ? Math.Max( LongestWanted, 64 ) : (float.TryParse( ConsoleSystem.GetValue( "r_max_anisotropy", "16" ), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float filter ) ? filter : 16) switch { < 8 => 1024, < 16 => 2048, _ => 0 };

	/// <summary>A texture's data as s&amp;box takes it, a DDS or bare pixels. Any thread can read it.</summary>
	internal sealed record Raw( byte[] Dds, byte[] Pixels = null, int Width = 0, int Height = 0, ImageFormat Format = default, int Mips = 0 );
	internal static Raw Read( GameMount host, string textureAsset, int longest )
	{
		var (dds, _, format) = host.Frostbite.ReadTextureDds( textureAsset, longest );
		if ( format.Dxgi is not (R8 or Rgba8Srgb) ) return new( dds );

		// Masks and noise maps: the engine's DDS reader does not know these two formats, its texture builder does.
		// (ReadTextureArray gives any 2D texture as one slice, in the builder's order.)
		var (data, header, _, _, mips) = host.Frostbite.ReadTextureArray( textureAsset, longest );
		return new( null, data, header.Width, header.Height, format.Dxgi == R8 ? ImageFormat.I8 : ImageFormat.RGBA8888, mips );
	}
	/// <summary>What <see cref="TextureReads"/> calls a texture.</summary>
	internal static string ReadKey( string textureAsset ) => "texture|" + textureAsset;

	/// <summary>The texture itself, which nobody here keeps (GameMount.LoadTexture).</summary>
	internal static Texture Make( GameMount host, string textureAsset )
	{
		var raw = TextureReads.Of<Raw>( ReadKey( textureAsset ) ) ?? Read( host, textureAsset, Longest );
		return raw.Dds is not null ? TextureLoader.FromDds( raw.Dds ) : Texture.Create( raw.Width, raw.Height, raw.Format ).WithData( raw.Pixels ).WithMips( raw.Mips ).WithStaticUsage().Finish();
	}
}
