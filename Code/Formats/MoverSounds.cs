using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

/// <summary>
/// The sounds of crowds. The members have none of their own: a BoidsProximityTrackerEntityData follows the camera and moves sounds
/// along with what is nearest in one swarm - its three closest members (ClosestMember1 to 3: drones, boats), or the closest
/// points of its two closest lines (ClosestLine1 and 2: the noise of a road, the murmur of a pavement).
/// </summary>
public sealed class MoverTracker
{
	/// <summary>The SwarmBlueprint it looks among, the last part of its name.</summary>
	public string Swarm;
	/// <summary>One per member followed.</summary>
	public readonly List<SoundGraph> Members = new();
	/// <summary>One per line followed, and how far above the line it is, metres.</summary>
	public readonly List<(SoundGraph Sound, float Up)> Lines = new();

	static int Id( string name ) => unchecked( (int)SoundGraph.Id( name ) );
	static readonly int[] Closest = [Id( "ClosestMember1" ), Id( "ClosestMember2" ), Id( "ClosestMember3" ), Id( "ClosestLine1" ), Id( "ClosestLine2" )];

	public static List<MoverTracker> Read( FrostbiteFileSystem fs, string level )
	{
		var result = new List<MoverTracker>(); if ( fs.ReadEbx( level ) is not { Root: not null } p ) return result;
		var read = new Dictionary<Guid, EbxPartition>(); var found = new Dictionary<EbxObject, MoverTracker>(); var patches = new Dictionary<string, SoundGraph>();
		EbxObject End( object o )
		{
			if ( o is not EbxPointer { Kind: EbxPointerKind.External } q ) return null;
			if ( !read.TryGetValue( q.FileGuid, out var e ) ) read[q.FileGuid] = e = fs.ReadEbx( q.FileGuid );
			return e?.Objects.FirstOrDefault( x => x?.InstanceGuid == q.InstanceGuid );
		}
		string Name( object o ) => o is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		MoverTracker Of( EbxObject o ) { if ( !found.TryGetValue( o, out var t ) ) result.Add( found[o] = t = new() ); return t; }

		foreach ( var l in p.Root.List( "LinkConnections" ).OfType<EbxObject>() )
			if ( End( l["Source"] ) is { Type: "BoidsProximityTrackerEntityData" } tracker && Name( End( l["Target"] )?["Blueprint"] ) is { } swarm ) Of( tracker ).Swarm = swarm[(swarm.LastIndexOf( '/' ) + 1)..];
		foreach ( var (c, which) in p.Root.List( "PropertyConnections" ).OfType<EbxObject>().Select( c => (c, Array.IndexOf( Closest, Convert.ToInt32( c["SourceFieldId"] ) )) ).Where( c => c.Item2 >= 0 ).OrderBy( c => c.Item2 ) )
		{
			if ( End( c["Source"] ) is not { Type: "BoidsProximityTrackerEntityData" } tracker || Name( End( c["Target"] )?["Sound"] ) is not { } sound ) continue;
			if ( !patches.TryGetValue( sound, out var patch ) ) patches[sound] = patch = SoundGraph.Read( fs, sound );
			if ( patch is null ) continue;
			if ( which < 3 ) Of( tracker ).Members.Add( patch ); else Of( tracker ).Lines.Add( (patch, (tracker[which == 3 ? "ClosestLine1Offset" : "ClosestLine2Offset"] as EbxObject)?.Get<float>( "y" ) ?? 0) );
		}
		result.RemoveAll( t => t.Swarm is null || t.Members.Count + t.Lines.Count == 0 ); return result;
	}
}
