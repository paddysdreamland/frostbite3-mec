using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>
/// What is heard of an AiNpc's body (characters/ainpc/ainpc), by the marks on the clips it plays: its PamMovementImpactSoundEntityData
/// turns a foot or hand coming down (FootPlantLeft, FootPlantWallRight, HandLandLeft, FootPlantLandHard ...) into an event of its own,
/// its AntEventEntityData does the same for a few other tags; the blueprint's event connections take each on to a sound entity, which
/// plays that event of its patch (ai_civ_movement for the steps). The bone a mark is heard from is the one the impact names.
/// </summary>
public sealed class NpcSounds
{
	public const string Blueprint = "characters/ainpc/ainpc";
	/// <summary>By the number of the mark (a tag's FbTagId or ImpactId): the patch, its event, and the bone it comes from (null: the body).</summary>
	public readonly Dictionary<int, List<(string Patch, uint Event, string Bone)>> ByMoment = new();
	/// <summary>The floor the steps are on, as the game numbers it (the patch's parameter, as the enemies' steps have it).</summary>
	public const uint Floor = 3580227872;

	public NpcSounds( FrostbiteFileSystem fs, string blueprint = Blueprint )
	{
		if ( fs.ReadEbx( blueprint ) is not { Root: { } root } p ) return;
		string Name( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		static int Id( object v ) => v is EbxObject o ? Id( o["Id"] ) : v is null ? 0 : unchecked( (int)Convert.ToInt64( v ) );
		var wires = root.List( "EventConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), Out: Id( c["SourceEvent"] ), To: p.Resolve( c["Target"] ), In: Id( c["TargetEvent"] )) ).ToList();
		void Add( int mark, EbxObject from, int ev, string bone )
		{
			foreach ( var w in wires.Where( w => w.From == from && w.Out == ev && w.To?.Type == "SoundEntityData" ) )
			{
				if ( Name( w.To["Sound"] ) is not { } patch ) continue; if ( !ByMoment.TryGetValue( mark, out var all ) ) ByMoment[mark] = all = new();
				if ( !all.Contains( (patch, unchecked( (uint)w.In ), bone) ) ) all.Add( (patch, unchecked( (uint)w.In ), bone) );
			}
		}
		foreach ( var impacts in p.Objects.Where( o => o?.Type == "PamMovementImpactSoundEntityData" ) )
			foreach ( var d in impacts.List( "SoundDatas" ).OfType<EbxObject>() ) Add( Id( d["ImpactId"] ), impacts, Id( d["EventHash"] ), d["ClosestBone"]?.ToString() is { Length: > 0 } b ? b : null );
		foreach ( var marks in p.Objects.Where( o => o?.Type == "AntEventEntityData" ) )
			foreach ( var e in marks.List( "OnEnterEvents" ).OfType<EbxObject>() ) Add( Id( e["TagId"] ), marks, Id( e["Event"] ), null );
	}
}
