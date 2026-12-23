using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>
/// The events of a voice-over logic asset (me_sound/logic/vo_autotriggers_ai) that a VoiceOverEventEntity raises, and what is said for
/// them: each event node's conversations, with the conditions they need, their chance, their group's patch, and the takes of their one
/// track, picked by the speaker's voice Index (VoiceOverIndexStart..Stop of its spawn template) through TakeIndexMapping. Read: conditions
/// that are interval nodes against a constant (a cooldown shared by all who use that interval; a conversation that is said starts its
/// interval anew), one group, one track spoken by the event's character, its take picked by the character's Index. A conversation with
/// anything else in it is left out, not guessed at (the AI barks of the enemies use more).
/// </summary>
public sealed class VoiceEvents
{
	public sealed class Talk
	{
		public string Patch; public int Chance = 100;
		/// <summary>The intervals it needs to have passed (by the interval asset's guid), how long each is, and the one it starts anew when said.</summary>
		public List<(Guid Interval, float Seconds)> Needs = new(); public Guid Restarts;
		public (int Min, int Max, int Take)[] Mapping = []; public List<(string Wave, Guid Face, float Lead)> Takes = new();
	}
	/// <summary>By the VoiceOverEvent's instance guid, in the order of the asset.</summary>
	public readonly Dictionary<Guid, List<Talk>> ByEvent = new();
	/// <summary>When each interval was last started anew, in the clock of whoever asks.</summary>
	readonly Dictionary<Guid, double> since = new();
	public const string AiTriggers = "me_sound/logic/vo_autotriggers_ai";
	/// <summary>The character field "Index" (VoiceOverObject in sound/logic/voiceover): its voice, from VoiceOverIndexStart..Stop.</summary>
	static readonly Guid IndexField = new( "6134698e-7b2c-4121-91e7-20db764af999" );

	public VoiceEvents( FrostbiteFileSystem fs, string asset = AiTriggers )
	{
		if ( fs.ReadEbx( asset ) is not { } p ) return;
		string Name( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		static Guid Instance( object v ) => v is EbxPointer q ? q.InstanceGuid : Guid.Empty;
		foreach ( var node in p.Objects.Where( o => o?.Type == "VoiceOverEventNode" ) )
		{
			if ( p.Resolve( node["Event"] ) is not { } ev ) continue;
			foreach ( var c in node.List( "Relationship" ).Select( p.Resolve ).Where( c => c?.Type == "VoiceOverConversationNode" ) )
			{
				if ( Read( c ) is not { } talk ) continue;
				if ( !ByEvent.TryGetValue( ev.InstanceGuid, out var all ) ) ByEvent[ev.InstanceGuid] = all = new();
				all.Add( talk );
			}
		}

		Talk Read( EbxObject c )
		{
			var talk = new Talk { Chance = Convert.ToInt32( c["Probability"] ?? 100 ) };
			if ( c["ConditionMode"]?.ToString() is { } mode && !mode.EndsWith( "_All" ) ) return null;
			foreach ( var cond in c.List( "Condition" ).OfType<EbxObject>() )
			{
				// an interval node, asked whether it has run out
				if ( p.Resolve( cond["TargetNode"] ) is not { Type: "VoiceOverIntervalNode" } interval || p.Resolve( cond["TargetValue"] ) != p.Resolve( interval["True"] ) ) return null;
				if ( (interval["Threshold"] as EbxObject) is not { } threshold || p.Resolve( threshold["TargetNode"] ) is not { Type: "VoiceOverConstantNode" } constant || p.Resolve( constant["Source"] ) is not { } value || value["Value"] is not IConvertible seconds ) return null;
				talk.Needs.Add( (Instance( interval["Interval"] ), Convert.ToSingle( seconds )) );
			}
			if ( p.Resolve( c["Interval"] ) is { Type: "VoiceOverIntervalNode" } own ) talk.Restarts = Instance( own["Interval"] );
			if ( c["Conversation"] is not EbxObject conversation ) return null;
			var groups = conversation.List( "Groups" ).Select( p.Resolve ).Where( g => g is not null ).ToList(); var tracks = conversation.List( "Tracks" ).Select( p.Resolve ).Where( t => t is not null ).ToList();
			if ( groups.Count != 1 || tracks.Count != 1 ) return null;
			var track = tracks[0]; talk.Patch = Name( groups[0]["Sound"] ); if ( talk.Patch is null ) return null;
			// spoken by the event's character, the take by its Index
			if ( (track["Source"] as EbxObject) is not { } source || p.Resolve( source["TargetNode"] ) is not { Type: "VoiceOverVariableNode" } who || p.Resolve( who["Source"] )?["Name"]?.ToString() != "Character" ) return null;
			if ( (track["TakeControl"] as EbxObject) is not { } control || p.Resolve( control["TargetNode"] ) is not { Type: "VoiceOverInfoNode" } info || Instance( info["Field"] ) != IndexField ) return null;
			talk.Mapping = track.List( "TakeIndexMapping" ).OfType<EbxObject>().Select( m => (Convert.ToInt32( m["TakeControlMin"] ?? 0 ), Convert.ToInt32( m["TakeControlMax"] ?? 0 ), Convert.ToInt32( m["TakeIndex"] ?? 0 )) ).ToArray();
			var clips = track.List( "Clips" ).Select( p.Resolve ).Where( x => x is not null ).ToList(); if ( clips.Count != 1 ) return null;
			foreach ( var take in clips[0].List( "Takes" ).OfType<EbxObject>() )
			{
				var meta = Meta( take["Meta"] );
				talk.Takes.Add( (Name( take["Wave"] ), meta?["FacialAnimation"] is EbxObject face && face["AssetGuid"] is Guid g ? g : Guid.Empty, meta is null ? 0 : MathF.Max( 0, -Convert.ToSingle( meta["AudioDelay"] ?? 0f ) )) );
			}
			return talk.Takes.Any( t => t.Wave is not null ) ? talk : null;
		}

		EbxObject Meta( object pointer )
		{
			if ( pointer is not EbxPointer { Kind: EbxPointerKind.External } q || fs.ReadEbx( q.FileGuid ) is not { } mp ) return p.Resolve( pointer );
			return mp.Objects.FirstOrDefault( o => o?.InstanceGuid == q.InstanceGuid );
		}
	}

	/// <summary>
	/// What a speaker with this voice Index says for an event now: the first of its conversations whose intervals have run out and whose
	/// chance comes up. Its interval starts anew. Null if none.
	/// </summary>
	public (string Wave, string Patch, Guid Face, float Lead)? Say( Guid ev, int index, double now, Random random )
	{
		if ( !ByEvent.TryGetValue( ev, out var talks ) ) return null;
		lock ( since )
			foreach ( var t in talks )
			{
				if ( t.Needs.Any( n => since.TryGetValue( n.Interval, out var at ) && now - at < n.Seconds ) ) continue;
				if ( random.Next( 100 ) >= t.Chance ) continue;
				int take = -1; foreach ( var (min, max, which) in t.Mapping ) if ( index >= min && index <= max ) { take = which; break; }
				if ( take < 0 || take >= t.Takes.Count || t.Takes[take].Wave is null ) continue;
				if ( t.Restarts != Guid.Empty ) since[t.Restarts] = now;
				var (wave, face, lead) = t.Takes[take]; return (wave, t.Patch, face, lead);
			}
		return null;
	}
}
