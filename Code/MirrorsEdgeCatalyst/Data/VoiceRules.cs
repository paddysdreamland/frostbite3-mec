using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>One of the things said in a conversation: by whom, and which recording each voice has for it.</summary>
public sealed class VoiceLine
{
	/// <summary>Guard, Guard.ClosestFriendly, Faith.ClosestEnemy, Global.LocalPlayer.ClosestEnemy, Guard1, Guard2.</summary>
	public string Speaker;
	/// <summary>By the number of the voice; null where that voice says nothing.</summary>
	public string[] Takes;
	/// <summary>One after the other in this order.</summary>
	public int Order;
	/// <summary>The patch it is heard through: a shout, talk, a radio.</summary>
	public string Through;
	/// <summary>The queue it goes through: Guard for nearly all they say, Dispatch for the radio. Null if it needs none.</summary>
	public string Queue;
	public float From, To;
}

/// <summary>Something to say, and when it may be.</summary>
public sealed class VoiceSaying
{
	/// <summary>It interrupts what is less important.</summary>
	public int Priority;
	/// <summary>It waits for its speaker to have finished, but only so many seconds.</summary>
	public bool Waits; public float Relevancy;
	/// <summary>Not within so many seconds of the last time anything under this name was said by anybody.</summary>
	public string Pause; public float PauseFor;
	public readonly List<(string A, string B, float Metres)> Within = new();
	/// <summary>Kinds of enemies that do not say it.</summary>
	public readonly List<string> NotBy = new();
	public readonly List<VoiceLine> Lines = new();
}

/// <summary>
/// What the enemies say and when (VO_AutoTriggers_AI): for each occasion the sayings there are, with their importance, pauses and
/// distances. Which occasion it is, the game's code says and a prefab of the same name, see CatalystVoices.
/// </summary>
public sealed class VoiceRules
{
	/// <summary>Whether one of the sayings is picked, or all of them are said.</summary>
	public sealed class Occasion { public bool One; public readonly List<VoiceSaying> Sayings = new(); }
	public readonly Dictionary<string, Occasion> Occasions = new();
	/// <summary>How many conversations a queue lets go on at once, all speakers together: one of the guards, one on the radio. 0 is any number.</summary>
	public readonly Dictionary<string, int> Queues = new();
	/// <summary>How a patch fades over the distance, and how much louder it is than the others.</summary>
	public readonly Dictionary<string, SoundGraph.Part> Patches = new();

	public VoiceRules( FrostbiteFileSystem fs )
	{
		if ( fs.ReadEbx( "me_sound/logic/vo_autotriggers_ai" ) is not { } p || fs.ReadEbx( "sound/logic/voiceover" ) is not { } common ) return;
		var shared = common.Objects.Where( o => o is not null && o.InstanceGuid != default ).GroupBy( o => o.InstanceGuid ).ToDictionary( g => g.Key, g => g.First() );
		foreach ( var q in common.Objects.Where( o => o?.Type == "VoiceOverConversationQueueGroup" ) ) Queues[q["Name"]?.ToString() ?? ""] = q["PolyphonyMode"]?.ToString().EndsWith( "Conversations" ) == true ? Convert.ToInt32( q["Polyphony"] ?? 0 ) : 0;
		EbxObject At( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q ? shared.GetValueOrDefault( q.InstanceGuid ) : p.Resolve( v ); string Name( EbxObject o ) => o?["Name"]?.ToString() ?? "";
		EbxObject Target( object side ) => At( (side as EbxObject)?["TargetNode"] );
		string File( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		string Who( EbxObject n ) => n?.Type switch { "VoiceOverVariableNode" => Name( At( n["Source"] ) ), "VoiceOverInfoNode" => Who( Target( n["Object"] ) ) + "." + Name( At( n["Field"] ) ), "VoiceOverGlobalNode" => "Global." + Name( At( n["Field"] ) ), _ => "" };
		// a constant is a number of its own or one that all share, which then has another one behind it
		float Constant( EbxObject node ) { if ( node is null || p.Resolve( node["Source"] ) is not { } s ) return 0; if ( s["Value"] is float own ) return own; return s.Fields.Values.Select( v => v is EbxPointer { Kind: EbxPointerKind.External } q ? shared.GetValueOrDefault( q.InstanceGuid ) : null ).FirstOrDefault( x => x is not null ) is { } far && common.Resolve( far["Source"] )?["Value"] is float number ? number : 0; }

		void Conditions( EbxObject n, VoiceSaying s )
		{
			foreach ( var c in n.List( "Condition" ).OfType<EbxObject>() )
				switch ( Target( c ) )
				{
					case { Type: "VoiceOverIntervalNode" } i: (s.Pause, s.PauseFor) = (Name( At( i["Interval"] ) ), Constant( Target( i["Threshold"] ) )); break;
					case { Type: "VoiceOverDistanceNode" } d: s.Within.Add( (Who( Target( d["A"] ) ).Replace( ".Position", "" ), Who( Target( d["B"] ) ).Replace( ".Position", "" ), Constant( Target( d["Threshold"] ) )) ); break;
					case { Type: "VoiceOverLabelNode" } l: s.NotBy.AddRange( l.List( "UnwantedLabels" ).Select( At ).Select( Name ) ); break;
				}
		}
		void Add( EbxObject n, List<EbxObject> above, Occasion to )
		{
			if ( n?.Type == "VoiceOverContainerNode" ) { foreach ( var r in n.List( "TrueRelationship" ) ) Add( p.Resolve( r ), [.. above, n], to ); to.One |= above.Count == 0 && n.List( "TrueRelationship" ).Count > 1; return; }
			if ( n?.Type != "VoiceOverConversationNode" || n["Conversation"] is not EbxObject talk ) return;
			var s = new VoiceSaying { Priority = Convert.ToInt32( talk["Priority"] ?? 0 ), Waits = talk["QueueMode"]?.ToString().EndsWith( "Never" ) != true, Relevancy = Convert.ToSingle( talk["Relevancy"] ?? 10 ) }; foreach ( var c in above.Append( n ) ) Conditions( c, s );
			foreach ( var track in talk.List( "Tracks" ).Select( p.Resolve ).Where( t => t is not null ) )
				foreach ( var clip in track.List( "Clips" ).Select( p.Resolve ).Where( c => c is not null ) )
				{
					var takes = clip.List( "Takes" ).OfType<EbxObject>().Select( t => File( t["Wave"] ) ).Select( w => w is null || w.EndsWith( "/silence" ) ? null : w ).ToArray(); var through = File( track["SamplerNode"] );
					s.Lines.Add( new() { Speaker = Who( Target( track["Source"] ) ), Takes = takes, Order = Convert.ToInt32( clip["SequenceIndex"] ?? 0 ), Through = through, Queue = At( track["QueueGroup"] ) is { } queue ? Name( queue ) : null, From = clip.Get<float>( "MinOffset" ), To = clip.Get<float>( "MaxOffset" ) } );
					if ( through is not null && !Patches.ContainsKey( through ) ) Patches[through] = Heard( fs, through );
				}
			s.Lines.Sort( ( a, b ) => a.Order.CompareTo( b.Order ) ); if ( s.Lines.Count > 0 ) to.Sayings.Add( s );
		}
		foreach ( var e in p.Objects.Where( o => o?.Type == "VoiceOverEventNode" ) )
		{
			if ( Name( p.Resolve( e["Event"] ) ) is not { Length: > 0 } name || !name.StartsWith( "VO_AI" ) && !name.StartsWith( "VO_Move" ) ) continue;
			var o = new Occasion { One = e["FlowMode"]?.ToString().EndsWith( "One" ) == true }; foreach ( var r in e.List( "Relationship" ) ) Add( p.Resolve( r ), new(), o ); if ( o.Sayings.Count > 0 ) Occasions[name] = o;
		}
		foreach ( var other in new[] { "me_sound/vo/vo_ai_emotes", "me_sound/vo/vo_ai_breath" } ) Patches.TryAdd( other, Heard( fs, other ) );
	}

	/// <summary>The output that stands where the speaker is; the other is for what comes back from the walls.</summary>
	internal static SoundGraph.Part Heard( FrostbiteFileSystem fs, string patch )
	{
		var cone = fs.ReadEbx( patch )?.Objects.FirstOrDefault( o => o?.Type == "ConeOutputNodeData" && o["OutputName"]?.ToString() == "Cone" ); if ( cone?["AttenuationCurve"] is not EbxObject curve ) return null;
		return new() { Gain = cone.Get<float>( "Gain" ), Curve = curve.List( "Points" ).OfType<EbxObject>().Select( q => (q.Get<float>( "X" ), q.Get<float>( "Y" ), q.Get<float>( "K" )) ).OrderBy( q => q.Item1 ).ToArray() };
	}
}
