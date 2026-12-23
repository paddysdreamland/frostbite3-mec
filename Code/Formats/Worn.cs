using System;
using System.Collections.Generic;
using System.Linq;
using Vec3 = System.Numerics.Vector3;

namespace Frostbite3.Formats;

/// <summary>Something that has fallen to pieces: a mesh of many parts, where each was and how fast it flies off (DebrisClusterData).</summary>
public sealed class Shards
{
	public string Mesh; public readonly List<(Vec3 At, Vec3 Goes)> Parts = new();
	/// <summary>By how much its speed varies from shard to shard, and how fast they may spin, in radians a second.</summary>
	public Vec3 Varies, Spins;

	public static Shards Read( FrostbiteFileSystem fs, string blueprint )
	{
		string Name( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		if ( fs.ReadEbx( blueprint ) is not { } p || p.Objects.FirstOrDefault( o => o?.Type == "DebrisClusterData" ) is not { } d || Name( d["Mesh"] ) is not { } mesh ) return null;
		var made = new Shards { Mesh = mesh, Varies = FxRecipe.ToVec3( d["PushVelocityRndMul"] ), Spins = FxRecipe.ToVec3( d["InitRotationRndMul"] ) }; var places = p.Objects.FirstOrDefault( o => o?.Type == "PhysicsEntityData" ) is { } body && Name( body["Asset"] ) is { } physics ? Blueprints.ReadHavok( fs, physics )?.PartTranslations : null;
		// the first is the whole, the rest are its pieces
		foreach ( var part in d.List( "PartHierarchy" ).OfType<EbxObject>().Skip( 1 ) ) { int i = Convert.ToInt32( part["PartIndex"] ); made.Parts.Add( (places is not null && i < places.Count ? places[i] : default, FxRecipe.ToVec3( part["LinearVelocity"] )) ); }
		return made;
	}
}

/// <summary>
/// Something worn that can break, as a Sentinel's helmet does (BreakableAttachments of PamCustomizeCharacterData): a mesh on a bone, of
/// which another part is seen the less there is left of it.
/// </summary>
public sealed class Worn
{
	public sealed class State { public float Health; public int Part; public readonly List<string> Shards = new(), Sounds = new(); }

	public string Mesh; public uint Bone; public Vec3 Offset;
	/// <summary>From whole to broken.</summary>
	public readonly List<State> States = new();
	/// <summary>What a blow on it sounds like and is made of, where that is not as on the bare head.</summary>
	public int Sound = -1, Material = -1;

	/// <summary>The one that is seen with so much left.</summary>
	public int StateOf( float left ) { int at = 0; for ( int i = 1; i < States.Count; i++ ) if ( left <= States[i].Health ) at = i; return at; }

	public static List<Worn> Read( FrostbiteFileSystem fs, string customization )
	{
		string Name( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null; var all = new List<Worn>();
		foreach ( var a in fs.ReadEbx( customization )?.Root?.List( "BreakableAttachments" ).OfType<EbxObject>() ?? [] )
		{
			if ( Name( a["Mesh"] ) is not { } blueprint || fs.ReadEbx( blueprint ) is not { } p || p.Objects.FirstOrDefault( o => o?.Type == "StaticModelEntityData" ) is not { } model || Name( model["Mesh"] ) is not { } mesh ) continue;
			var w = new Worn { Mesh = mesh, Bone = unchecked( (uint)Convert.ToInt64( a["BoneID"] ) ), Offset = FxRecipe.ToVec3( a["Offset"] ) };
			if ( a.List( "ImpactZoneMappings" ).OfType<EbxObject>().FirstOrDefault() is { } zone ) { w.Sound = Convert.ToInt32( zone["SoundMaterial"] ); if ( (zone["EffectMaterial"] as EbxObject)?["Packed"] is { } packed ) w.Material = PhysicsMaterials.Number( Convert.ToUInt32( packed ) ); }
			foreach ( var h in p.Objects.Where( o => o?.Type == "HealthStateData" ).OrderByDescending( o => Convert.ToSingle( o["Health"] ) ) )
			{
				var s = new State { Health = Convert.ToSingle( h["Health"] ), Part = Convert.ToInt32( h["PartIndex"] ) };
				foreach ( var o in h.List( "Objects" ).Select( p.Resolve ) ) if ( Name( o?["Blueprint"] ) is { } shards ) s.Shards.Add( shards ); else if ( Name( o?["Sound"] ) is { } sound ) s.Sounds.Add( sound );
				w.States.Add( s );
			}
			if ( w.States.Count > 0 ) all.Add( w );
		}
		return all;
	}
}
