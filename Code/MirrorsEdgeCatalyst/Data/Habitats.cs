using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using System.Numerics;
using Frostbite3.Formats;

/// <summary>
/// What a habitat's timeline does to the characters and things it has tracks for (an AiNpc's activity: Noah at his table, Rebecca at
/// hers): where the character stands (its "Connect" bone on a locator), the animation clips it plays and when, and what it holds on
/// which bone. All of it is the timeline's; how a clip's time is found from the timeline's is read from the keyframe's own fields.
/// </summary>
public sealed class Activity
{
	/// <summary>One clip on a character's track: from Time for Length seconds of the timeline, trimmed, sped up, looping or not.</summary>
	public readonly record struct Clip( float Time, float Length, Guid Controller, float StartTrim, float EndTrim, float Offset, float Scale, bool Loops );

	/// <summary>A game state of the character's animation tree the timeline sets (ANTSignalTrack): which, and from when to what.</summary>
	public readonly record struct Signal( Guid State, (float Time, int Value)[] Keys )
	{
		/// <summary>Its value at a time of the timeline; null before its first key.</summary>
		public int? At( float time ) { int? v = null; foreach ( var (t, x) in Keys ) if ( t <= time ) v = x; else break; return v; }
	}

	/// <summary>A line the character says (PamVOEntityTrack): when, the dialog wave, the patch, the face clip that starts then and how long before the voice it starts.</summary>
	public readonly record struct Line( float Time, string Wave, string Patch, Guid Face, float Lead );

	public sealed class Part { public LogicGraph.Node Character, Place; public Clip[] Clips = []; public Signal[] Signals = []; public Line[] Lines = []; }
	public sealed class Held { public LogicGraph.Node Thing, Holder; public string Bone; public Matrix4x4 Offset = Matrix4x4.Identity; }

	/// <summary>
	/// A sound the timeline starts: when and the patch. From an asset layer, the parameter the wave is handed in under and the wave; from an
	/// event layer (the hammer blows of a construction worker), the patch's event in <paramref name="Layer"/> and no wave. Where it is heard:
	/// the bone of whom its transform track attaches it to, if it has one.
	/// </summary>
	public readonly record struct Sound( float Time, string Patch, uint Layer, string Wave, LogicGraph.Node On = null, string Bone = null );

	public readonly List<Part> Characters = new(); public readonly List<Held> Things = new(); public readonly List<Sound> Sounds = new();
	public float Length; public bool Loops;

	const int Entity = 1697507582;

	public static Activity Read( LogicGraph g, LogicGraph.Node timeline )
	{
		var p = timeline.In.Part; var a = new Activity { Length = timeline.Data.Get<float>( "EndTime" ), Loops = timeline.Data.Get<bool>( "Looping" ) };
		LogicGraph.Node NodeOf( EbxObject o ) => o is not null && timeline.In.Nodes.TryGetValue( o, out var n ) ? n : null;
		var parent = new Dictionary<EbxObject, EbxObject>();
		void Walk( EbxObject o, int depth ) { if ( o is null || depth > 8 ) return; foreach ( var c in o.List( "Children" ).Concat( o.List( "LayerTracks" ) ).Concat( o.List( "SignalTracks" ) ).Concat( o.List( "SoundTracks" ) ).Concat( o.List( "TransformTracks" ) ).Append( o["ClipTrack"] ).Append( o["BlendTrack"] ).Select( p.Resolve ).Where( c => c is not null ) ) { parent[c] = o; Walk( c, depth + 1 ); } }
		var data = p.Resolve( timeline.Data["TimelineData"] ); if ( data is null ) return a; Walk( data, 0 );
		// what an entity track is for: the thing it links to (a character's proxy, an object, a locator)
		LogicGraph.Node Target( EbxObject track ) { for ( var t = track; t is not null; t = parent.GetValueOrDefault( t ) ) if ( t.Type == "EntityTrackData" ) return g.Link( NodeOf( t ), Entity ); return null; }
		bool Below( EbxObject o, string type ) { for ( var t = parent.GetValueOrDefault( o ); t is not null; t = parent.GetValueOrDefault( t ) ) if ( t.Type == type ) return true; return false; }
		foreach ( var track in parent.Keys.Where( o => o.Type == "EntityTrackData" ) )
		{
			var who = Target( track ); if ( who is null ) continue;
			var under = parent.Where( kv => IsUnder( kv.Key, track ) ).Select( kv => kv.Key ).ToList();
			bool IsUnder( EbxObject o, EbxObject top ) { for ( var t = parent.GetValueOrDefault( o ); t is not null; t = parent.GetValueOrDefault( t ) ) if ( t == top ) return true; return false; }
			// its own attachment, not that of a sound track below it (which is the sound's)
			var attach = under.FirstOrDefault( o => o.Type == "AttachTransformLayerData" && !Below( o, "SoundEntityTrackData" ) );
			// a character's proxy; or a prefab whose spawned creature the track plays clips on (Kuma)
			if ( who.Type is "CharacterProxyData" or "PamCharacterProxyData" || who.Type == "SpatialPrefabReferenceObjectData" && under.Any( o => o.Type == "ANTClipKeyframeTrackData" ) )
			{
				var part = new Part { Character = who };
				// it stands with its Connect bone where the attached entity is: a locator
				if ( attach is not null && p.Resolve( attach["AttachEntity"] ) is { } on ) part.Place = Target( on ) is { } loc ? g.Origin( loc ) : null;
				part.Clips = under.Where( o => o.Type == "ANTClipKeyframeTrackData" ).SelectMany( k => k.List( "Keyframes" ).Select( p.Resolve ) ).Where( k => k?.Type == "ANTClipKeyframe" ).Select( k => new Clip(
					k.Get<float>( "Time" ), k.Get<float>( "Length" ), (k["Controller"] as EbxObject)?["AssetGuid"] is Guid id ? id : Guid.Empty, k.Get<float>( "ClipStartTrim" ), k.Get<float>( "ClipEndTrim" ),
					k.Get<float>( "ClipCycleStartOffset" ), k.Get<float>( "ClipTimeScale", 1 ), k["ClipEndRule"]?.ToString()?.Contains( "Loop" ) == true ) ).OrderBy( c => c.Time ).ToArray();
				// the game states it sets: look-at target and style, glances, brows (enum tracks; others are not read)
				part.Signals = under.Where( o => o.Type == "ANTEnumTrackData" && (o["Signal"] as EbxObject)?["AssetGuid"] is Guid ).Select( o => new Signal( (Guid)((EbxObject)o["Signal"])["AssetGuid"],
					o.List( "Keyframes" ).Select( k => k as EbxObject ?? p.Resolve( k ) ).Where( k => k is not null ).Select( k => (k.Get<float>( "Time" ), Convert.ToInt32( k["Value"] ?? 0 )) ).OrderBy( k => k.Item1 ).ToArray() ) ).Where( s => s.Keys.Length > 0 ).ToArray();
				// what it says: the asset layer of its voice track (the face clip leads; the voice starts |AudioDelay| into it, as the clips show)
				part.Lines = under.Where( o => o.Type == "PamVOEntityTrackData" ).SelectMany( vo => under.Where( l => l.Type == "VOSoundEntityTrackAssetLayerData" && parent.GetValueOrDefault( l ) == vo ).SelectMany( l => l.List( "Keyframes" ).Select( k => k as EbxObject ?? p.Resolve( k ) ) )
					.Where( k => k is not null && g.NameOf( k["Asset"] ) is not null ).Select( k => new Line( k.Get<float>( "Time" ), g.NameOf( k["Asset"] ), g.NameOf( vo["Sound"] ), (k["AnimAsset"] as EbxObject)?["AssetGuid"] is Guid id ? id : Guid.Empty, MathF.Max( 0, -k.Get<float>( "AudioDelay" ) ) ) ) ).OrderBy( l => l.Time ).ToArray();
				a.Characters.Add( part );
			}
			else if ( attach is not null && attach["ParentBoneName"]?.ToString() is { Length: > 0 } bone && p.Resolve( attach["AttachEntity"] ) is { } holder )
				a.Things.Add( new Held { Thing = who, Holder = Target( holder ), Bone = bone, Offset = attach["AttachOffset"] is EbxObject off ? Transforms.LinearTransform( off ) : Matrix4x4.Identity } );
		}
		// the sounds it starts: the asset layers of its sound tracks (Kuma's purr), and their event layers (a worker's hammer blows), heard from
		// the bone of whom the track's transform layer attaches them to
		foreach ( var st in parent.Keys.Where( o => o.Type == "SoundEntityTrackData" ) )
		{
			if ( g.NameOf( st["Sound"] ) is not { } patch ) continue;
			var fixedTo = parent.Where( kv => kv.Key.Type == "AttachTransformLayerData" && Below( kv.Key, "SoundEntityTrackData" ) && Up( kv.Key, "SoundEntityTrackData" ) == st ).Select( kv => kv.Key ).FirstOrDefault();
			var on = fixedTo is not null && p.Resolve( fixedTo["AttachEntity"] ) is { } holder ? Target( holder ) : null; string bone = fixedTo?["ParentBoneName"]?.ToString() is { Length: > 0 } b ? b : null;
			uint Hash( EbxObject layer ) => unchecked( (uint)Convert.ToInt32( layer["LayerHash"] ?? 0 ) );
			foreach ( var layer in parent.Where( kv => kv.Value == st && kv.Key.Type == "SoundEntityTrackAssetLayerData" ).Select( kv => kv.Key ) )
				foreach ( var k in layer.List( "Keyframes" ).Select( x => x as EbxObject ?? p.Resolve( x ) ).Where( k => k is not null && k.Get<bool>( "TriggerDefaultStartEvent", true ) ) )
					if ( g.NameOf( k["Asset"] ) is { } wave ) a.Sounds.Add( new( k.Get<float>( "Time" ), patch, Hash( layer ), wave, on, bone ) );
			foreach ( var layer in parent.Where( kv => kv.Value == st && kv.Key.Type == "SoundEntityTrackEventLayerData" ).Select( kv => kv.Key ) )
				foreach ( var k in layer.List( "Keyframes" ).Select( x => x as EbxObject ?? p.Resolve( x ) ).Where( k => k is not null ) )
					a.Sounds.Add( new( k.Get<float>( "Time" ), patch, Hash( layer ), null, on, bone ) );
		}
		EbxObject Up( EbxObject o, string type ) { for ( var t = parent.GetValueOrDefault( o ); t is not null; t = parent.GetValueOrDefault( t ) ) if ( t.Type == type ) return t; return null; }
		a.Sounds.Sort( ( x, y ) => x.Time.CompareTo( y.Time ) );
		return a;
	}

	/// <summary>The clip a character plays at a moment of the timeline, and how far into it; null between clips.</summary>
	public static (Clip Clip, float At)? At( Part part, float time, float clipLength )
	{
		foreach ( var c in part.Clips.Reverse() )
		{
			if ( time < c.Time || c.Length > 0 && time > c.Time + c.Length ) continue;
			float span = MathF.Max( clipLength - c.StartTrim - c.EndTrim, 0.01f ), into = (time - c.Time) * c.Scale + c.Offset;
			return (c, c.StartTrim + (c.Loops ? (into % span + span) % span : Math.Clamp( into, 0, span )));
		}
		return null;
	}
}
