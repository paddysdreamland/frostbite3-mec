using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>One material slot of a mount model: which material of the game's mesh it is (and which sub-material and pass of it).</summary>
sealed record ModelSlot( Material Material, int MaterialId, int Sub, bool Pass, string Name );

/// <summary>
/// Object variations: one mesh in another livery. A fifth of the city's objects (69,054 of 323,340) name one, and it can
/// change textures, colours and the shader itself: colordecal_01 is authored yellow and stands around the city in turquoise,
/// purple, teal and grey. The model stays shared; a varied object overrides the slots its variation changes.
/// </summary>
static class Variations
{
	sealed class Built { public string Mesh; public ModelSlot[] Slots; }

	// Alive exactly as long as the model. It also keeps the model's materials alive, and through them the texture arrays they
	// reach by index (TextureArrays.KeepAlive): the engine's own model holds only native handles.
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Model, Built> built = new();
	// what a variation makes of each of a mesh's materials (null: as it was); dropped with the lifted materials
	static readonly Dictionary<(string Mesh, uint Variation), SectionMaterial[]> resolved = new();

	/// <summary>Remember how a model's slots map to its mesh's materials.</summary>
	public static Model Remember( Model model, string mesh, List<ModelSlot> slots )
	{
		if ( model is not null ) built.AddOrUpdate( model, new Built { Mesh = mesh, Slots = slots.ToArray() } );
		return model;
	}

	public static void Clear() { lock ( resolved ) resolved.Clear(); }

	/// <summary>Look a mesh's variation up in the game's data; cheap once known. Any thread: the level does it while it reads a zone.</summary>
	public static SectionMaterial[] Prepare( GameMount host, string mesh, uint variation )
	{
		lock ( resolved ) if ( resolved.TryGetValue( (mesh, variation), out var known ) ) return known;
		var found = Array.Empty<SectionMaterial>();
		if ( host.Frostbite.ReadEbx( mesh ) is { } ebx && host.Materials.VariationsOf( ebx ).Contains( variation ) )
			found = Enumerable.Range( 0, ebx.Root.List( "Materials" ).Count ).Select( i => host.Materials.Resolve( ebx, i, variation ) ).ToArray();
		lock ( resolved ) return resolved.TryGetValue( (mesh, variation), out var first ) ? first : resolved[(mesh, variation)] = found;
	}

	/// <summary>
	/// Dress those slots of a renderer in a variation of another mesh that look as that mesh does: a Sentinel's body is one mesh, but what becomes
	/// of his armour is down for the piece of it that the game also has by itself.
	/// </summary>
	public static void Swap( GameMount host, ModelRenderer renderer, string piece, uint variation )
	{
		if ( renderer.Model is not { } model || !built.TryGetValue( model, out var info ) || host.Frostbite.ReadEbx( info.Mesh ) is not { } whole || host.Frostbite.ReadEbx( piece ) is not { } part ) return; var livery = Prepare( host, piece, variation ); static string Looks( SectionMaterial m ) => m is null ? null : string.Join( ";", m.AllTextures.Select( t => t.Parameter + "=" + t.Texture ) );
		for ( int k = 0; k < livery.Length; k++ )
		{
			if ( livery[k] is not { ShaderName: not null } cracked || Looks( host.Materials.Resolve( part, k ) ) is not { Length: > 0 } was || Looks( cracked ) == was ) continue;
			for ( int i = 0; i < model.Materials.Length; i++ ) if ( info.Slots.FirstOrDefault( s => ReferenceEquals( s.Material, model.Materials[i] ) ) is { } slot && Looks( host.Materials.Resolve( whole, slot.MaterialId ) ) == was ) LiftedMaterials.Dress( host, renderer, i, cracked, $"{slot.Name}_{variation:X8}", slot.Pass, slot.Sub );
		}
	}

	/// <summary>Dress a renderer in an object variation (its name's hash). Slots the variation says nothing about stay as they are.</summary>
	public static void Apply( GameMount host, ModelRenderer renderer, uint variation )
	{
		if ( variation == 0 || renderer.Model is not { } model || !built.TryGetValue( model, out var info ) ) return;
		var livery = Prepare( host, info.Mesh, variation );
		if ( livery.Length == 0 ) return;   // no rows: the game draws the mesh as it is
		var materials = model.Materials;
		for ( int i = 0; i < materials.Length; i++ )
		{
			if ( info.Slots.FirstOrDefault( s => ReferenceEquals( s.Material, materials[i] ) ) is not { } slot ) continue;
			if ( slot.MaterialId < livery.Length && livery[slot.MaterialId] is { ShaderName: not null } sm ) LiftedMaterials.Dress( host, renderer, i, sm, $"{slot.Name}_{variation:X8}", slot.Pass, slot.Sub );
		}
	}
}
