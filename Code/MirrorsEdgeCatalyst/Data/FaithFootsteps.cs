using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;
using Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// Faith's footsteps: the material grid turns the number on a piece of collision into a sound number (<see cref="PhysicsMaterial"/>), and
/// her footstep patch holds one wave for each of those, in their order.
/// </summary>
public sealed class FaithFootsteps
{
	/// <summary>Waves by sound number, for running, walking, landing and pushing off.</summary>
	public string[] Run = [], Walk = [], Land = [], Launch = [];
	/// <summary>How loud each of them is played, by the same numbers: glass one and a half times as loud as concrete, a grating half.</summary>
	public float[] RunLevel = [], WalkLevel = [], LandLevel = [], LaunchLevel = [];

	public static FaithFootsteps Read( FrostbiteFileSystem fs )
	{
		var result = new FaithFootsteps();
		if ( fs.ReadEbx( "me_sound/character/faith/footsteps/faith_footplant" ) is { } patch )
		{
			var tables = patch.Objects.Where( o => o.Type == "WaveSwitcherNodeData" ).Select( o => o.List( "Waves" ).Select( w => w is EbxPointer p && fs.EbxByGuid.TryGetValue( p.FileGuid, out var name ) ? name : null ).ToArray() ).Where( t => t.Length > 60 ).ToList();
			// the patch does not say which table is which movement, but the waves' names do: for plain concrete and for one more sound
			string[] Table( string concrete, int sound, string also ) => tables.FirstOrDefault( t => t[0]?.EndsWith( "/" + concrete ) == true && t[sound]?.EndsWith( "/" + also ) == true ) ?? [];
			// from a table of waves to what plays it, and from there to the table its loudness comes from
			static int Port( object port ) => port is EbxObject o && o.Get<bool>( "IsConnected" ) ? Convert.ToInt32( o["ValueIndex"] ) : -1;
			float[] Levels( string[] table )
			{
				var plain = Enumerable.Repeat( 1f, table.Length ).ToArray();
				if ( table.Length == 0 || patch.Objects.FirstOrDefault( o => o?.Type == "WaveSwitcherNodeData" && o.List( "Waves" ).Select( w => w is EbxPointer p && fs.EbxByGuid.TryGetValue( p.FileGuid, out var name ) ? name : null ).SequenceEqual( table ) ) is not { } switcher ) return plain;
				int wave = Port( switcher["Wave"] );
				if ( wave < 0 || patch.Objects.FirstOrDefault( o => o?.Type == "SamplerNodeData" && Port( o["ExternalWave"] ) == wave ) is not { } player ) return plain;
				int level = Port( player["Amplitude"] );
				if ( level < 0 ) return player["Amplitude"] is EbxObject fixed_ && Convert.ToSingle( fixed_["UnconnectedValue"] ) is > 0 and var same ? Enumerable.Repeat( same, table.Length ).ToArray() : plain;
				return patch.Objects.FirstOrDefault( o => o?.Type == "SimpleValueSelectorNodeData" && Port( o["Out"] ) == level ) is { } selector ? selector.List( "OutValues" ).Select( v => Convert.ToSingle( v is EbxObject o ? o["UnconnectedValue"] : v ) ).ToArray() : plain;
			}
			result.Run = Table( "me_footstep_concreterun", 3, "me_footsteps_concrete_grit_jog_step_faith" );
			result.Walk = Table( "me_footstep_concretewalk", 3, "me_footsteps_concrete_grit_walking_faith" );
			result.Land = Table( "me_footstep_concrete_land", 60, "me_faith_water_shallow_land" );
			result.Launch = Table( "me_footstep_concreterunrelease", 3, "me_footsteps_concrete_grit_sprint_release_faith_01" );
			(result.RunLevel, result.WalkLevel, result.LandLevel, result.LaunchLevel) = (Levels( result.Run ), Levels( result.Walk ), Levels( result.Land ), Levels( result.Launch ));
		}
		return result;
	}
}
