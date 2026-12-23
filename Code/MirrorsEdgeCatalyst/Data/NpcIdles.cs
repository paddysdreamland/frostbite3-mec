using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>
/// The idle an AiNpc stands in while nothing else plays: the first state of ANT's NPC.Locomotion flow ("NPC Stand Idle Node") loops
/// NPC_Idle_DatabaseWrapper, a context database whose entries are keyed by game states (which character, how alert, standing or
/// crouching). Every key cell is a bitmap of the enumeration's values; the first entry whose cells all hold the character's values is
/// played. The character's values are the game states its customization writes (AntGameStates), the rest their defaults. An entry can
/// be a clip, or an enumeration chooser (by a game state, as the character's values give it; with no entry for the value, the entry that
/// has none) that ends in a clip or an idle controller:
/// still poses out of a pose library, each held a while and blended into the next, with an additive clip over them. Ours: the first
/// match wins (the database's own tie rule is not known).
/// </summary>
public static class NpcIdles
{
	/// <summary>A plain clip; or still poses (a pose library clip, each frame one), held so long, blended so long, with an additive over them.</summary>
	public sealed record Idle( string Clip, string Poses = null, float HoldMin = 0, float HoldMax = 0, float Blend = 0, string Additive = null );

	/// <param name="written">game state name to value, as the customization writes them</param>
	public static Idle For( AntPackage p, IReadOnlyDictionary<string, int> written )
	{
		var db = p.Find( "ContextDatabaseAsset", "NPC_Idle_Database" ); if ( !db.Valid ) return null;
		int Value( AntPackage.Item state ) => state.Valid && written.TryGetValue( state.String( "__name" ), out int v ) ? v : state.Valid ? state.Int( "Default" ) : 0;
		// what each column asks: its game state's value for this character
		var values = db.Inside( "FieldDescriptionAssets" ).Select( f => Value( p.Find( f.Guid( "GameStateDriverAsset0" ) ) ) ).ToArray();
		foreach ( var entry in db.Inside( "EntryAssets" ) )
		{
			var cells = entry.Inside( "Cells" ); if ( cells.Length < values.Length ) continue;
			bool holds = true; for ( int i = 0; i < values.Length && holds; i++ ) holds = values[i] is >= 0 and < 32 && (cells[i].Int( "Int0" ) & (1 << values[i])) != 0;
			if ( holds && Of( p, p.Find( entry.Guid( "Asset" ) ), Value, 0 ) is { } idle ) return idle;
		}
		return null;
	}

	static Idle Of( AntPackage p, AntPackage.Item a, Func<AntPackage.Item, int> value, int depth )
	{
		if ( !a.Valid || depth > 6 ) return null;
		switch ( a.TypeName )
		{
			case "ClipControllerAsset": return new( a.String( "__name" ) );
			case "LoopingControllerAsset": return Of( p, p.Find( a.Guid( "SubjectControllerAsset" ) ), value, depth + 1 );
			case "IdleControllerAsset":
				if ( p.Find( a.Guid( "StillPoses" ) ) is not { Valid: true } poses ) return null;
				var additive = p.Find( a.Guid( "AdditiveAnimation1" ) );
				// blend times are in ticks of 1/60 s, as the sequences' are
				return new( null, poses.String( "__name" ), a.Float( "StillPoseHoldDurationMin" ), a.Float( "StillPoseHoldDurationMax" ), a.Float( "IdlePostureBlendDuration" ) / 60, additive.Valid ? additive.String( "__name" ) : null );
			case "ChooserControllerAsset":
				// an enumeration chooser: the entry for the value its game state has for this character, else the first
				var policy = p.Find( a.Guid( "PolicyAsset" ) ); if ( !policy.Valid || policy.TypeName != "EnumChooserPolicyAsset" ) return null;
				var all = p.Find( policy.Guid( "EnumerationAsset" ) ).Guids( "EnumerationValues" ).ToList(); int v = value( p.Find( policy.Guid( "GameStateAsset" ) ) );
				var entries = a.Guids( "EntryAssetList" ).Select( p.Find ).Where( e => e.Valid ).ToList(); if ( entries.Count == 0 ) return null;
				// the entry for the value, else the one without a value (its default), else the first
				var chosen = entries.FirstOrDefault( e => all.IndexOf( e.Guid( "EnumerationValueAsset" ) ) == v ); if ( !chosen.Valid ) chosen = entries.FirstOrDefault( e => e.Guid( "EnumerationValueAsset" ) == Guid.Empty ); if ( !chosen.Valid ) chosen = entries[0];
				return Of( p, p.Find( chosen.Base.Guid( "ControllerAsset" ) ), value, depth + 1 );
		}
		return null;
	}
}
