using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;
using Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>All faces of the city: the libraries, whose which is (VisualUnlockAsset.FacePoserLibrary), and the expressions.</summary>
public sealed class Faces
{
	readonly Dictionary<string, FacePoses> libraries = new(); readonly Dictionary<string, string> byMesh = new( StringComparer.OrdinalIgnoreCase ); readonly Dictionary<string, FaceTake> takes = new();
	public FaceTake this[string name] => takes.GetValueOrDefault( name );

	public Faces( FrostbiteFileSystem fs )
	{
		var p = new AntPackage( fs.Read( fs.Res["animations/antanimations/levels/sp/sp_maincity/sp_maincity_win32_antstate"] ) );      // 295 MB, only held in here
		foreach ( var name in FacePoses.All( p ) ) if ( FacePoses.Read( p, name ) is { } f ) libraries[name] = f;
		foreach ( var name in p.Names( "ClipControllerAsset" ).Where( n => n.StartsWith( "Face_" ) ) ) foreach ( var rig in new[] { "Enemy", "Male" } ) if ( FaceTake.Of( AntClip.Read( p, name, rig ) ) is { } take ) { takes[name] = take; break; }
		foreach ( var unlock in fs.EbxRootType.Where( x => x.Value == "VisualUnlockAsset" ).Select( x => x.Key ) )
		{
			if ( fs.ReadEbx( unlock ) is not { Root: { } o } asset || o["FacePoserLibrary"] is not EbxObject which || which["AssetGuid"] is not Guid id || id == default || p.Export( id ) is not { Valid: true } library ) continue;
			if ( EnemyKind.Garment( fs, asset ) is { Mesh: { } mesh } ) byFolder[Folder( mesh )] = byMesh[mesh] = library.String( "__name" );
		}
	}

	/// <summary>
	/// The library for a head, or for whoever wears several parts. Each has the calm face of its own head, so one that has none gets no other's;
	/// only lashes, glasses and the like that were forgotten go with the head they are beside.
	/// </summary>
	public FacePoses For( params string[] meshes )
	{
		foreach ( var m in meshes ) if ( byMesh.TryGetValue( m, out var name ) && libraries.TryGetValue( name, out var f ) ) return f;
		foreach ( var m in meshes ) if ( byFolder.TryGetValue( Folder( m ), out var name ) && libraries.TryGetValue( name, out var f ) ) return f;
		return null;
	}
	readonly Dictionary<string, string> byFolder = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>characters/female/cat for characters/female/cat/head/cat_head_mesh.</summary>
	static string Folder( string mesh ) { var parts = mesh.Split( '/' ); return parts.Length < 4 ? mesh : string.Join( '/', parts.Take( 3 ) ); }
	public FacePoses Named( string name ) => libraries.GetValueOrDefault( name );
	public string NameFor( string mesh ) => byMesh.GetValueOrDefault( mesh );
}
