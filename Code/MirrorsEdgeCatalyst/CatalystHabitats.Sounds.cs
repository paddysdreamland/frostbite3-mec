using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// What is heard of the characters of a sub-level or work spot: the sound tracks of their timelines (a worker's hammer blows, Kuma's purr),
/// the sound entities their prefabs' logic starts (the sparring kicks of the lair's runners), and their bodies' own: each mark on the clip
/// they play (a foot or hand coming down) as the AiNpc blueprint wires it to a patch (<see cref="NpcSounds"/>).
/// </summary>
public sealed partial class CatalystHabitats
{
	static (FrostbiteFileSystem Of, NpcSounds Sounds, VoiceEvents Voices) shared; static readonly object bodyLock = new();
	/// <summary>Read once for the install, for all who are heard (the voice events' intervals are shared by all speakers, as the game's are).</summary>
	(NpcSounds Sounds, VoiceEvents Voices) Shared { get { lock ( bodyLock ) { if ( shared.Of != Mount.Frostbite ) shared = (Mount.Frostbite, new NpcSounds( Mount.Frostbite ), new VoiceEvents( Mount.Frostbite )); return (shared.Sounds, shared.Voices); } } }
	NpcSounds BodySounds => Shared.Sounds;

	/// <summary>A voice-over event entity's event is raised by whom it speaks for: the line the voice logic gives its voice, if any, with its face.</summary>
	void Voiced( LogicGraph.Node node )
	{
		var who = Graph.Speaker( node ); var person = who is null ? null : people.FirstOrDefault( p => p.Spawner == who || p.Proxies.Contains( who ) );
		var line = person is not null && person.Body.IsValid() && node.Data["VoEvent"] is EbxPointer q ? Shared.Voices.Say( q.InstanceGuid, person.Voice, Time.Now, Random.Shared ) : null;
		if ( LogLogic ) Log.Info( $"Catalyst logic: voice event {node} by {(person is null ? "nobody built (" + who + ")" : person.Template + " voice " + person.Voice)}: {line?.Wave ?? "nothing (cooldown or no take)"}" );
		if ( person is not null && line is { } said ) Speak( person, said.Wave, said.Patch, said.Face, said.Lead );
	}

	/// <summary>Where a character of the logic is now, in the game's metres (its chest), for the triggers that look at it.</summary>
	System.Numerics.Vector3? Whereabouts( LogicGraph.Node node ) =>
		people.FirstOrDefault( p => p.Spawner == node || p.Proxies.Contains( node ) ) is { } p && Bone( p, "Spine2" ) is { } b ? new System.Numerics.Vector3( b.Position.y, b.Position.z, b.Position.x ) / Metre : null;
	/// <summary>What each sound entity plays now, for its Stop.</summary>
	readonly Dictionary<LogicGraph.Node, FrostbiteOneShots.Shot> sounding = new();

	/// <summary>The sounds of a playing timeline whose moments have passed since it was last looked at, that are this person's: those its track attaches to one of its proxies, or, attached to nobody, those of a timeline whose first character it is.</summary>
	void TimelineSounds( Person person, LogicGraph.Node timeline, Activity act, float at )
	{
		if ( act.Sounds.Count == 0 || Scene.GetSystem<FrostbiteOneShots>() is not { } ears ) return;
		float was = person.Played.GetValueOrDefault( timeline, -1 ); person.Played[timeline] = at; bool round = at < was;
		foreach ( var s in act.Sounds )
		{
			if ( round ? s.Time <= was && s.Time > at : s.Time <= was || s.Time > at ) continue;
			var owner = s.On ?? act.Characters.FirstOrDefault()?.Character; if ( owner is null || !person.Proxies.Contains( owner ) ) continue;
			string bone = s.Bone ?? "Head"; Func<Vector3?> from = () => Bone( person, bone )?.Position ?? HeadOf( person );
			if ( s.Wave is null ) ears.Play( Mount, s.Patch, s.Layer, from ); else ears.Play( Mount, s.Patch, SoundGraph.Start, from, asset: (s.Layer, s.Wave) );
		}
	}

	/// <summary>A sound entity of the logic got an event: its patch plays it, from the bone a playing timeline holds it on, else from where it stands. Its Stop ends what it plays.</summary>
	void Sounded( LogicGraph.Node node, int ev )
	{
		if ( Scene.GetSystem<FrostbiteOneShots>() is not { } ears || Named( node.Data["Sound"] ) is not { } patch ) return; uint what = unchecked( (uint)ev );
		if ( what == SoundGraph.Stop ) { if ( sounding.Remove( node, out var playing ) ) playing?.Stop(); return; }
		sounding[node] = ears.Play( Mount, patch, what, () => SoundAt( node ) );
	}

	Vector3? SoundAt( LogicGraph.Node node )
	{
		foreach ( var timeline in Graph.Playing.Keys )
			foreach ( var h in ActivityOf( timeline ).Things )
				if ( h.Thing == node && h.Holder is { } holder && people.FirstOrDefault( p => p.Proxies.Contains( holder ) ) is { } p && Bone( p, h.Bone ) is { } b ) return b.Position;
		return CatalystLevel.ToTransform( Graph.Where( node ) ).Position;
	}

	/// <summary>The marks of the clip its body plays that have passed since the last frame: each as the AiNpc blueprint has it heard.</summary>
	void BodyMarks( Person person )
	{
		if ( !person.Body.IsValid() ) return; var sequence = person.Body.Sequence; string name = person.Playing; float now = sequence.Time;
		var hips = Bone( person, "Hips" )?.Position; float dt = Time.Delta;
		// how fast it goes, for the steps (metres a second, across the ground)
		if ( hips is { } h && person.Walked is { } before && dt > 0 ) person.Pace = person.Pace * 0.8f + 0.2f * (h - before).WithZ( 0 ).Length / Metre / dt; person.Walked = hips;
		var (heardClip, heardAt) = person.Marked; person.Marked = (name, now);
		if ( name is null || name != heardClip || !person.Clips.TryGetValue( name, out var clip ) || clip.Moments.Count == 0 ) return;
		bool round = now < heardAt - 0.05f;
		foreach ( var m in clip.Moments ) if ( round ? m.At > heardAt || m.At <= now : m.At > heardAt && m.At <= now ) Hear( person, m );
	}

	void Hear( Person person, ClipMoment m )
	{
		if ( !BodySounds.ByMoment.TryGetValue( m.Id, out var wired ) || Scene.GetSystem<FrostbiteOneShots>() is not { } ears ) return;
		foreach ( var (patch, what, bone) in wired )
		{
			if ( Bone( person, bone ?? "Spine2" ) is not { } b ) continue; var at = b.Position;
			// the floor it comes down on: below it; for a foot on a wall, the wall past it as seen from the hips (ours)
			var from = at + Vector3.Up * 0.3f * Metre; var to = at - Vector3.Up * 0.6f * Metre;
			if ( m.Name.Contains( "Wall" ) && Bone( person, "Hips" ) is { } hips ) { var away = (at - hips.Position).WithZ( 0 ); if ( away.Length > 1 ) { from = hips.Position.WithZ( at.z ); to = at + away.Normal * 0.4f * Metre; } }
			var tr = Scene.Trace.Ray( from, to ).IgnoreGameObjectHierarchy( person.Root ).WithoutTags( "trigger", "npc", "player", "ragdoll", "debris" ).Run();
			(uint, float)[] floor = tr.Hit ? [(NpcSounds.Floor, SurfaceLoader.Number( tr.Surface ))] : null;
			ears.Play( Mount, patch, what, () => at, 0, person.Pace, floor );
		}
	}
}
