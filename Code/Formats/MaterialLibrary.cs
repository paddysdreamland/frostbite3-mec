using System;
using System.Collections.Generic;

namespace Frostbite3.Formats;

/// <summary>What a placeholder material needs for one mesh section.</summary>
public class SectionMaterial
{
	public string MaterialName;
	public string ShaderName;          // ShaderGraph or SurfaceShaderPreset asset, for reference
	public string Diffuse, Normal, Rsm; // TextureAsset names, null when absent
	/// <summary>DiffuseColor vector parameter (rgb), when any level of the material sets one.</summary>
	public float[] DiffuseColor;
	public readonly List<(string Parameter, string Texture)> AllTextures = new();
	/// <summary>Every VectorParameter (x,y,z,w), BoolParameter and VectorArrayParameter (one float[] per element), outer levels overriding inner.</summary>
	public readonly Dictionary<string, float[]> Vectors = new();
	public readonly Dictionary<string, bool> Bools = new();
	public readonly Dictionary<string, float[][]> Arrays = new();
}

/// <summary>
/// Default-appearance textures for every mesh material, from the 509 MeshVariationDatabases
/// (variation hash 0). The mesh EBX carries no textures; the database row for
/// (mesh partition, MeshMaterial instance) does. Entries are identical across databases, so the
/// first one wins.
/// </summary>
public class MaterialLibrary
{
	readonly FrostbiteFileSystem fs;
	// mesh partition guid -> material instance guid -> (parameter, texture partition guid)
	readonly Dictionary<Guid, Dictionary<Guid, List<(string, Guid)>>> defaults = new();

	// (mesh partition, variation name hash) -> material instance -> its MeshMaterialVariation, if it has one, and the row's textures
	readonly Dictionary<(Guid Mesh, uint Variation), Dictionary<Guid, (EbxPointer? Own, List<(string, Guid)> Textures)>> varied = new();
	readonly Dictionary<Guid, List<uint>> variationsOf = new();

	public int DatabaseCount { get; private set; }

	/// <summary>The variations a mesh comes in, by name hash.</summary>
	public IReadOnlyList<uint> VariationsOf( EbxPartition mesh ) => variationsOf.TryGetValue( mesh.FileGuid, out var v ) ? v : Array.Empty<uint>();

	public MaterialLibrary( FrostbiteFileSystem fs ) => this.fs = fs;

	public void Build()
	{
		foreach ( var (name, entry) in fs.Ebx )
		{
			if ( !name.EndsWith( "meshvariationdb_win32", StringComparison.OrdinalIgnoreCase ) &&
				!name.EndsWith( "meshvariationdb", StringComparison.OrdinalIgnoreCase ) ) continue;

			var db = EbxReader.Read( fs.Read( entry ) );
			if ( db.Root?.Type != "MeshVariationDatabase" ) continue;
			DatabaseCount++;

			foreach ( EbxObject e in db.Root.List( "Entries" ) )
			{
				if ( e["Mesh"] is not EbxPointer { Kind: EbxPointerKind.External } mesh ) continue;
				if ( e.Get<uint>( "VariationAssetNameHash" ) is var hash and not 0 ) { AddVariation( mesh.FileGuid, hash, e ); continue; }
				if ( !defaults.TryGetValue( mesh.FileGuid, out var materials ) )
					defaults[mesh.FileGuid] = materials = new();

				foreach ( EbxObject m in e.List( "Materials" ) )
				{
					if ( m["Material"] is not EbxPointer { Kind: EbxPointerKind.External } mat ) continue;
					if ( materials.ContainsKey( mat.InstanceGuid ) ) continue;
					var textures = new List<(string, Guid)>();
					foreach ( EbxObject tp in m.List( "TextureParameters" ) )
						if ( tp["Value"] is EbxPointer { Kind: EbxPointerKind.External } tex )
							textures.Add( (tp.Get<string>( "ParameterName" ), tex.FileGuid) );
					materials[mat.InstanceGuid] = textures;
				}
			}
		}
	}

	void AddVariation( Guid mesh, uint hash, EbxObject entry )
	{
		if ( varied.ContainsKey( (mesh, hash) ) ) return;   // the same in every database
		var rows = varied[(mesh, hash)] = new();
		if ( !variationsOf.TryGetValue( mesh, out var all ) ) variationsOf[mesh] = all = new();
		all.Add( hash );
		foreach ( EbxObject m in entry.List( "Materials" ) )
		{
			if ( m["Material"] is not EbxPointer { Kind: EbxPointerKind.External } mat || rows.ContainsKey( mat.InstanceGuid ) ) continue;
			var textures = new List<(string, Guid)>();
			foreach ( EbxObject tp in m.List( "TextureParameters" ) )
				if ( tp["Value"] is EbxPointer { Kind: EbxPointerKind.External } tex )
					textures.Add( (tp.Get<string>( "ParameterName" ), tex.FileGuid) );
			rows[mat.InstanceGuid] = (m["MaterialVariation"] is EbxPointer { Kind: EbxPointerKind.External } own ? own : null, textures);
		}
	}

	/// <summary>
	/// Resolve one material of a mesh, or what an object variation makes of it: null where the variation has no row for it. Texture roles follow Frosty's Catalyst preview: a parameter
	/// starting "Diffuse" is the diffuse, starting "Normal" the normal map, exactly "RSM" the RSM.
	/// </summary>
	public SectionMaterial Resolve( EbxPartition mesh, int materialIndex, uint variation = 0 )
	{
		var result = new SectionMaterial();
		var list = mesh.Root.List( "Materials" );
		if ( materialIndex < 0 || materialIndex >= list.Count ) return variation == 0 ? result : null;
		var material = mesh.Resolve( list[materialIndex] );
		if ( material is null ) return variation == 0 ? result : null;

		// A variation brings a shader instance of its own. Where that names a shader it is a whole one and stands in place of the mesh material's;
		// where it names none it only changes some of the values. Taken for nothing until 2026-12-17: 1,151 materials of 654 meshes were drawn
		// without their variation, the dark arms of one of the first Protectors among them.
		EbxObject changes = null;
		var shader = material.Get<EbxObject>( "Shader" );
		List<(string, Guid)> rows = null;
		if ( variation != 0 )
		{
			if ( !varied.TryGetValue( (mesh.FileGuid, variation), out var changed ) || !changed.TryGetValue( material.InstanceGuid, out var row ) ) return null;
			rows = row.Textures;
			if ( row.Own is { } own && fs.ReadEbx( own.FileGuid )?.Objects.FirstOrDefault( o => o.InstanceGuid == own.InstanceGuid )?.Get<EbxObject>( "Shader" ) is { } theirs ) { if ( theirs["Shader"] is EbxPointer { Kind: EbxPointerKind.External } ) shader = theirs; else changes = theirs; }
			if ( changes is not null && defaults.TryGetValue( mesh.FileGuid, out var before ) && before.TryGetValue( material.InstanceGuid, out var had ) ) rows = [.. had, .. rows];
		}
		else if ( defaults.TryGetValue( mesh.FileGuid, out var materials ) ) materials.TryGetValue( material.InstanceGuid, out rows );

		var textures = new List<(string, Guid)>();
		// innermost preset first, then each outer level, then the database row: later entries override
		CollectInstance( shader, textures, result, 0 ); CollectInstance( changes, textures, result, 0 );
		if ( rows is not null ) textures.AddRange( rows );

		// Later entries override earlier ones with the same parameter name.
		var merged = new Dictionary<string, Guid>();
		var order = new List<string>();
		foreach ( var (parameter, guid) in textures )
		{
			if ( !merged.ContainsKey( parameter ) ) order.Add( parameter );
			merged[parameter] = guid;
		}

		foreach ( var parameter in order )
		{
			var guid = merged[parameter];
			if ( !fs.EbxByGuid.TryGetValue( guid, out var texture ) ) continue;
			result.AllTextures.Add( (parameter, texture) );
			// an exact "Diffuse"/"Normal" beats a longer name like "DiffuseDetail"
			if ( parameter.StartsWith( "Diffuse", StringComparison.Ordinal ) ) { if ( result.Diffuse is null || parameter == "Diffuse" ) result.Diffuse = texture; }
			else if ( parameter.StartsWith( "Normal", StringComparison.Ordinal ) ) { if ( result.Normal is null || parameter == "Normal" ) result.Normal = texture; }
			else if ( parameter == "RSM" ) result.Rsm = texture;
		}
		return result;
	}

	/// <summary>
	/// A SurfaceShaderInstanceDataStruct names either a ShaderGraph or a SurfaceShaderPreset, which
	/// holds another instance struct of its own. Walk to the ShaderGraph, adding the innermost
	/// level's textures first so outer levels override them.
	/// </summary>
	void CollectInstance( EbxObject instance, List<(string, Guid)> textures, SectionMaterial result, int depth )
	{
		if ( instance is null || depth > 8 ) return;
		if ( instance["Shader"] is EbxPointer { Kind: EbxPointerKind.External } sp && fs.EbxByGuid.TryGetValue( sp.FileGuid, out var name ) )
		{
			var target = fs.ReadEbx( sp.FileGuid );
			if ( target?.Root?.Type == "SurfaceShaderPreset" )
				CollectInstance( target.Root.Get<EbxObject>( "ShaderPreset" ), textures, result, depth + 1 );
			else
				result.ShaderName = name;
		}

		foreach ( EbxObject vp in instance.List( "VectorParameters" ) )
			if ( vp.Get<string>( "ParameterName" ) is { } vn && Floats( vp["Value"] ) is { } vv ) result.Vectors[vn] = vv;
		foreach ( EbxObject bp in instance.List( "BoolParameters" ) )
			if ( bp.Get<string>( "ParameterName" ) is { } bn && bp["Value"] is bool bv ) result.Bools[bn] = bv;
		foreach ( EbxObject ap in instance.List( "VectorArrayParameters" ) )
			if ( ap.Get<string>( "ParameterName" ) is { } an )
				result.Arrays[an] = ap.List( "Values" ).Select( Floats ).Where( x => x is not null ).ToArray();

		foreach ( EbxObject vp in instance.List( "VectorParameters" ) )
			if ( vp.Get<string>( "ParameterName" ) == "DiffuseColor" && vp["Value"] is EbxObject v )
				result.DiffuseColor = new[] { v.Get<float>( "x" ), v.Get<float>( "y" ), v.Get<float>( "z" ) };

		foreach ( EbxObject tp in instance.List( "TextureParameters" ) )
			if ( tp["Value"] is EbxPointer { Kind: EbxPointerKind.External } tex )
				textures.Add( (tp.Get<string>( "ParameterName" ), tex.FileGuid) );
	}

	static float[] Floats( object v ) => v switch
	{
		float f => new[] { f },
		int i => new[] { (float)i },
		uint u => new[] { (float)u },
		EbxObject o when o.Type.StartsWith( "Vec" ) => o.Fields.Values.Select( Convert.ToSingle ).ToArray(),
		_ => null,
	};
}
