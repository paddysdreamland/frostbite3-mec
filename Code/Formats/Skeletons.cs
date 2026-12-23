using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>SkeletonAsset: bones by name, their parents, and the pose they are modelled in.</summary>
public sealed class Skeleton
{
	public string Name;
	public string[] Bones;
	public int[] Parents;                     // -1 at the root; a parent can come after its children
	public Matrix4x4[] Local, Model;          // relative to the parent, and in the model's space
	internal uint[] Hashes;                   // djb2 of the lower-case names, which is what meshes carry

	/// <summary>A pose given bone by bone relative to the parents, in the model's space.</summary>
	public Matrix4x4[] ToModel( Matrix4x4[] local )
	{
		var model = new Matrix4x4[local.Length]; var done = new bool[local.Length];
		void Do( int i )
		{
			if ( done[i] ) return;
			done[i] = true;
			int p = Parents[i];
			if ( p < 0 || p >= local.Length ) { model[i] = local[i]; return; }
			Do( p ); model[i] = local[i] * model[p];
		}
		for ( int i = 0; i < local.Length; i++ ) Do( i );
		return model;
	}
}

/// <summary>
/// The install's skeletons, and which one a skinned mesh belongs to. No asset says that, but every skinned mesh lists its bones
/// by index and name hash, and only one kind of skeleton has those names in those places.
/// </summary>
public sealed class Skeletons
{
	readonly List<Skeleton> all = new(); readonly GameProfile profile = GameProfile.None;
	public IReadOnlyList<Skeleton> All => all;

	public Skeletons( FrostbiteFileSystem fs )
	{
		profile = fs.Profile;
		foreach ( var name in fs.EbxRootType.Where( x => x.Value == "SkeletonAsset" ).Select( x => x.Key ).OrderBy( x => x, StringComparer.Ordinal ) )
			if ( fs.ReadEbx( name )?.Root is { } o && Read( name, o ) is { } skeleton ) all.Add( skeleton );
	}

	static Skeleton Read( string name, EbxObject o )
	{
		var bones = o.List( "BoneNames" ).OfType<string>().ToArray(); var parents = o.List( "Hierarchy" ).Select( Convert.ToInt32 ).ToArray(); var local = o.List( "LocalPose" ).OfType<EbxObject>().Select( Transforms.LinearTransform ).ToArray();
		if ( bones.Length == 0 || parents.Length != bones.Length || local.Length != bones.Length ) return null;
		var skeleton = new Skeleton { Name = name, Bones = bones, Parents = parents, Local = local, Hashes = bones.Select( Hash ).ToArray() };
		skeleton.Model = skeleton.ToModel( local );
		return skeleton;
	}

	static uint Hash( string name ) { uint h = 5381; foreach ( char c in name.ToLowerInvariant() ) h = h * 33 ^ c; return h; }

	/// <summary>
	/// The skeleton of a skinned mesh, or null. Men, women, heels and enemies share their bones' names, so several can fit: then
	/// the folder the character is in decides, and after that whichever has its bones nearest to the vertices they move.
	/// </summary>
	public Skeleton Of( MeshSetLod lod, string meshName, byte[] buffer )
	{
		if ( lod.BoneHashes.Length == 0 ) return null;
		var fits = all.Where( s => Fits( s, lod ) ).ToList();
		foreach ( var kind in profile.CharacterKinds )
		{
			if ( !meshName.StartsWith( profile.CharacterFolder + kind + "/", StringComparison.OrdinalIgnoreCase ) ) continue;
			var same = fits.Where( s => s.Name[(s.Name.LastIndexOf( '/' ) + 1)..].StartsWith( profile.SkeletonPrefix + kind, StringComparison.OrdinalIgnoreCase ) ).ToList();
			if ( same.Count > 0 ) fits = same;
			break;
		}
		if ( fits.Count < 2 ) return fits.FirstOrDefault();

		var off = new double[fits.Count];
		foreach ( var section in lod.Sections.Where( lod.IsRenderable ) )
		{
			var g = MeshGeometry.Decode( lod, section, buffer );
			if ( g.BoneIndices is null || g.BoneWeights is null ) continue;
			for ( int v = 0; v < g.Positions.Length; v += 5 )
				for ( int k = 0; k < g.BoneWeights[v].Length; k++ )
				{
					int bone = lod.BoneOf( section, g.BoneIndices[v][k] ); if ( g.BoneWeights[v][k] <= 0 || bone < 0 ) continue;
					for ( int f = 0; f < off.Length; f++ )
						if ( bone < fits[f].Bones.Length ) off[f] += g.BoneWeights[v][k] * Vector3.Distance( fits[f].Model[bone].Translation, g.Positions[v] );
				}
		}
		return fits[Array.IndexOf( off, off.Min() )];
	}

	public static bool Fits( Skeleton s, MeshSetLod lod )
	{
		for ( int i = 0; i < lod.BoneHashes.Length; i++ ) if ( lod.BoneIndices[i] >= s.Hashes.Length || s.Hashes[lod.BoneIndices[i]] != lod.BoneHashes[i] ) return false;
		return true;
	}
}
