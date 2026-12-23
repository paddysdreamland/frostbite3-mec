using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>
/// What is heard of an enemy, and when: the animations mark moments by name (<see cref="ClipMoment"/>), and two small prefabs wire each
/// of those to an event of a sound patch (ai_character_audio_prefab, ai_combat_audio). A patch holds the sounds of many things.
/// </summary>
public sealed class CharacterSounds
{
	/// <summary>By the number of the mark.</summary>
	public readonly Dictionary<int, List<(string Patch, uint Event)>> ByMoment = new();
	static readonly string[] Wired = ["characters/ai_character_audio_prefab", "sound/logic/ai_combat_audio"];

	/// <summary>The rustle of somebody who strikes: wired to a switch of the animation (AI.Melee.AttackSoundTrigger), not to a mark.</summary>
	public const string AttackRustle = "me_sound/character/ai/ai_melee_attack_generic_foley", RagdollFall = "me_sound/character/ai/ai_ragdoll_collisionvelocitybased", FaithStruck = "me_sound/character/faith/melee/faith_damage_impacts_combat";
	/// <summary>The events of <see cref="FaithStruck"/>: MeleeDamage and BulletDamage.</summary>
	public const uint Blow = 933142026, Bullet = 1274488808;

	/// <summary>Their own footsteps, for 62 floors, and their armour with it; its event for a foot coming down, and what it wants to know of the floor.</summary>
	public const string Steps = "me_sound/character/ai/ai_armoured_movement"; public const uint Step = 1397969808, Floor = 3580227872;

	public CharacterSounds( FrostbiteFileSystem fs )
	{
		string Name( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		static int Id( object v ) => v is EbxObject o ? Id( o["Id"] ) : v is null ? 0 : unchecked( (int)Convert.ToInt64( v ) );
		foreach ( var prefab in Wired )
		{
			if ( fs.ReadEbx( prefab ) is not { Root: { } root } p ) continue; var wires = root.List( "EventConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), Out: Id( c["SourceEvent"] ), To: p.Resolve( c["Target"] ), In: Id( c["TargetEvent"] )) ).ToList();
			foreach ( var marks in p.Objects.Where( o => o?.Type == "AntEventEntityData" ) ) foreach ( var e in marks.List( "OnEnterEvents" ).OfType<EbxObject>() )
				foreach ( var w in wires.Where( w => w.From == marks && w.Out == Id( e["Event"] ) && w.To?.Type == "SoundEntityData" ) )
				{
					if ( Name( w.To["Sound"] ) is not { } patch ) continue; int mark = Id( e["TagId"] ); if ( !ByMoment.TryGetValue( mark, out var all ) ) ByMoment[mark] = all = new();
					if ( !all.Contains( (patch, unchecked( (uint)w.In )) ) ) all.Add( (patch, unchecked( (uint)w.In )) );
				}
		}
	}

	/// <summary>
	/// The voices somebody can have: a label and a range of numbers in the spawn template. Which label has which recordings is in the game's
	/// code: Melee 1 to 3 has to be krugersec01 to 03, as Ranged, 11 to 13, and Sentinel, 21 and 22, have those of their numbers.
	/// </summary>
	public static List<string> Voices( FrostbiteFileSystem fs, string template )
	{
		if ( fs.ReadEbx( template )?.Root is not { } t ) return []; int from = Convert.ToInt32( t["VoiceOverIndexStart"] ?? 0 ), to = Convert.ToInt32( t["VoiceOverIndexStop"] ?? 0 );
		return from <= 0 ? [] : Enumerable.Range( from, Math.Max( to - from, 0 ) + 1 ).Select( i => $"me_sound/vo/auto/krugersec{i:00}/vo_auto_krugersec{i:00}_" ).Where( v => fs.Ebx.ContainsKey( v + "emote_melee" ) ).ToList();
	}
}
