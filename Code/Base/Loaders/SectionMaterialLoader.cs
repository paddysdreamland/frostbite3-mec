using System;
using System.Collections.Generic;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.Base;

/// <summary>
/// One of a mesh's game materials as an s&amp;box material, for making things with them (2026-12-22): mount://&lt;ident&gt;/&lt;mesh&gt;/&lt;slot&gt;_&lt;name&gt;.vmat,
/// the name from its diffuse texture, else its shader. Built on demand on this machine with the lifted shader (LiftedMaterials); while that
/// compiles, the checker stand-in, which the sweep (LiftedMaterialSystem) swaps for the real material on every renderer wearing it. The mesh's
/// default look (variation 0). A material Frostbite draws twice (an emissive or edge pass over it) gives its main pass only: a resource is one
/// material. Developer only: the asset browser lists them, the game's menus do not.
/// </summary>
public sealed class SectionMaterialLoader( string mesh, int slot ) : ResourceLoader<GameMount>
{
	protected override object Load() => Make( Host, mesh, slot, Path );

	/// <summary>The material under its mount path (a scene saves that name and loads it again through the mount).</summary>
	internal static Material Make( GameMount host, string mesh, int slot, string path )
	{
		if ( host?.Frostbite?.ReadEbx( mesh ) is not { Root: not null } p || host.Materials?.Resolve( p, slot ) is not { ShaderName: not null } sm ) return host?.Fallback;
		return LiftedMaterials.Named( host, sm, path, $"{mesh[(mesh.LastIndexOf( '/' ) + 1)..]}_{slot}" );
	}

	/// <summary>The game material a mount material path stands for (mount://&lt;ident&gt;/&lt;mesh&gt;/&lt;slot&gt;_&lt;name&gt;.vmat): its mesh and slot; null for any other path.</summary>
	public static (string Mesh, int Slot)? Parse( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		string p = path.Replace( '\\', '/' );
		if ( p.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) ) { int s = p.IndexOf( '/', "mount://".Length ); if ( s < 0 ) return null; p = p[(s + 1)..]; }
		if ( p.EndsWith( ".vmat", StringComparison.OrdinalIgnoreCase ) ) p = p[..^5];
		int cut = p.LastIndexOf( '/' ); if ( cut <= 0 ) return null;
		string leaf = p[(cut + 1)..]; int us = leaf.IndexOf( '_' );
		return int.TryParse( us > 0 ? leaf[..us] : leaf, out int slot ) ? (p[..cut], slot) : null;
	}

	/// <summary>The paths a mesh's materials are registered at, slot by slot (variation 0); slots without a shader are left out.</summary>
	internal static IEnumerable<(int Slot, string Path)> Paths( MaterialLibrary materials, string mesh, EbxPartition p )
	{
		var list = p.Root.List( "Materials" );
		for ( int i = 0; i < list.Count; i++ )
		{
			if ( materials.Resolve( p, i ) is not { ShaderName: not null } sm ) continue;
			string from = sm.Diffuse ?? sm.ShaderName; string label = from[(from.LastIndexOf( '/' ) + 1)..];
			yield return (i, $"{mesh}/{i}_{label}");
		}
	}
}
