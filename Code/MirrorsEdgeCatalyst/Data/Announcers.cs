using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using System.Numerics;
using Frostbite3.Formats;

/// <summary>
/// Something that speaks whenever a level-wide channel ticks: the propaganda speakers of Downtown and the construction site, and
/// the blimps. All of it is the data's. The level sends the tick (a delay of 30 s that restarts itself, layer6_global_sound); a
/// gate in the prefab passes it on while it is open; it opens when the player comes within its sphere and shuts when they leave
/// (it starts open); then one of the prefab's enabled announcements is picked at random (PamRandomActionSelector), or the one sound
/// there is is started. The stages a story mission switches on (Enabled from a mission's status) stay off: the city shows the time
/// before the story. A blimp also hums while the player is within its sphere (the same area trigger starts and stops its engine).
/// Without a channel: a sound that an area trigger starts when the player comes in and stops when they leave, the trigger switched on
/// and off by the time of day (the Downtown nightclub's music, 18:00 to 05:00).
/// </summary>
public sealed class Announcer
{
	public string Name, Channel;
	/// <summary>The gate's sphere, metres.</summary>
	public float Radius;
	/// <summary>What it may say, one picked each time.</summary>
	public SoundGraph[] Says = [];
	/// <summary>What plays while the player is within <see cref="Radius"/>, if anything: the blimp's engine, the club's music.</summary>
	public SoundGraph Hum;
	/// <summary>Seconds of the day from which and until which its trigger is on; null: always.</summary>
	public (float On, float Off)? Hours;
	/// <summary>The middle of the trigger's sphere in the prefab, and in the world.</summary>
	public Matrix4x4 GateLocal = Matrix4x4.Identity, GateTransform;
	/// <summary>The value its sound gives out that the lights beside it take (the club's LightIntensity); 0: none.</summary>
	public uint Pulse;
	/// <summary>Where the sound stands in the prefab.</summary>
	public Matrix4x4 Local = Matrix4x4.Identity;
	/// <summary>Where it stands in the world, metres, Y up; on <see cref="Carrier"/> if something moves it.</summary>
	public Matrix4x4 Transform; public Carrier Carrier;

	static int Id( string name ) { uint h = 5381; foreach ( var c in name ) h = (h * 33) ^ (byte)c; return (int)h; }
	static readonly int Start = Id( "Start" ), Out = Id( "Out" ), In = Id( "In" ), Open = Id( "Open" ), OnEnter = Id( "OnEnter" ), Enabled = Id( "Enabled" ), Transform_ = Id( "Transform" ), Enable = Id( "Enable" ), TurnedOn = Id( "OnTurnedOn" ), TurnedOff = Id( "OnTurnedOff" );

	/// <summary>The same prefab placed elsewhere.</summary>
	public Announcer At( Matrix4x4 parent, Carrier carrier ) => new() { Name = Name, Channel = Channel, Radius = Radius, Says = Says, Hum = Hum, Hours = Hours, Pulse = Pulse, Local = Local, Transform = Local * parent, GateLocal = GateLocal, GateTransform = GateLocal * parent, Carrier = carrier };

	public Vector3 Position( double running ) => Carrier is null ? Transform.Translation : (Carrier.Place( Transform ) * Carrier.World( running )).Translation;
	public Vector3 GateAt( double running ) => Carrier is null ? GateTransform.Translation : (Carrier.Place( GateTransform ) * Carrier.World( running )).Translation;
	/// <summary>Whether its trigger is on at this time of day, seconds (below 0: not known, so on).</summary>
	public bool Running( float seconds ) => Hours is not { } h || seconds < 0 || (h.On <= h.Off ? seconds >= h.On && seconds < h.Off : seconds >= h.On || seconds < h.Off);

	static readonly ConcurrentDictionary<string, Announcer> known = new( StringComparer.OrdinalIgnoreCase );
	static readonly Announcer None = new();
	/// <summary>Prefabs whose sounds could not be read, and why.</summary>
	public static readonly ConcurrentBag<string> Failed = new();

	/// <summary>Null if the prefab says nothing on a channel.</summary>
	public static Announcer Read( FrostbiteFileSystem fs, string prefab, EbxPartition p )
	{
		if ( p?.Root is null || !p.Objects.Any( o => o?.Type == "SoundEntityData" ) ) return null;
		// a prefab that cannot be read says nothing, and costs its zone nothing
		var found = known.GetOrAdd( prefab, _ => { try { return Make( fs, prefab, p ) ?? None; } catch ( Exception e ) { Failed.Add( $"{prefab}: {e.Message}" ); return None; } } );
		return found == None ? null : found;
	}

	sealed class Gate { public string Channel; public float Radius; public EbxObject Trigger; }

	static string Named( FrostbiteFileSystem fs, object pointer ) => pointer is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
	static int Event( object spec ) => Convert.ToInt32( (spec as EbxObject)?["Id"] ?? 0 );
	static List<(EbxObject From, int Out, EbxObject To, int In)> Events( EbxPartition p ) => p.Root.List( "EventConnections" ).OfType<EbxObject>().Select( c => (p.Resolve( c["Source"] ), Event( c["SourceEvent"] ), p.Resolve( c["Target"] ), Event( c["TargetEvent"] )) ).Where( c => c.Item1 is not null && c.Item3 is not null ).ToList();
	static List<(EbxObject From, int Out, EbxObject To, int In)> Wires( EbxPartition p, string kind ) => p.Root.List( kind ).OfType<EbxObject>().Select( c => (p.Resolve( c["Source"] ), Convert.ToInt32( c["SourceFieldId"] ?? 0 ), p.Resolve( c["Target"] ), Convert.ToInt32( c["TargetFieldId"] ?? 0 )) ).Where( c => c.Item1 is not null && c.Item3 is not null ).ToList();

	/// <summary>A gate fed by a channel, with the sphere that opens it. In a prefab of its own (PropagandaSpeakerSpatialLogic) it passes the tick out through the prefab's interface.</summary>
	static (Gate Gate, int Out)? Ticks( FrostbiteFileSystem fs, EbxPartition p, EbxObject source, int depth )
	{
		var events = Events( p );
		if ( source.Type == "EventGateEntityData" )
		{
			var channel = events.FirstOrDefault( e => e.To == source && e.In == In && e.From.Type == "SchematicChannelEntityData" ).From; if ( channel is null ) return null;
			var gate = new Gate { Channel = Named( fs, channel["Channel"] ) };
			gate.Trigger = events.FirstOrDefault( e => e.To == source && e.In == Open && e.Out == OnEnter && e.From.Type == "PamAreaTriggerData" ).From;
			if ( gate.Trigger is not null ) gate.Radius = Wires( p, "LinkConnections" ).Where( l => l.From == gate.Trigger && l.To.Type == "SphereData" ).Select( l => l.To.Get<float>( "Radius" ) ).FirstOrDefault();
			return gate.Channel is null ? null : (gate, Out);
		}
		if ( source.Type == "SpatialPrefabReferenceObjectData" && depth < 4 && Named( fs, source["Blueprint"] ) is { } inner && fs.ReadEbx( inner ) is { Root: not null } q )
		{
			// what the inner prefab sends out of its interface, if a gate's Out is what it sends
			var face = q.Resolve( q.Root["Interface"] ); if ( face is null ) return null;
			foreach ( var e in Events( q ) ) if ( e.To == face && e.Out == Out && Ticks( fs, q, e.From, depth + 1 ) is { } t ) return (t.Gate, e.In);
		}
		return null;
	}

	static Announcer Make( FrostbiteFileSystem fs, string prefab, EbxPartition p )
	{
		var events = Events( p ); var values = Wires( p, "PropertyConnections" ); var links = Wires( p, "LinkConnections" );
		var graphs = new Dictionary<string, SoundGraph>( StringComparer.OrdinalIgnoreCase );
		SoundGraph Graph( EbxObject sound ) { if ( Named( fs, sound["Sound"] ) is not { } n ) return null; if ( !graphs.TryGetValue( n, out var g ) ) graphs[n] = g = SoundGraph.Read( fs, n ); return g; }

		foreach ( var source in p.Objects.Where( o => o?.Type is "EventGateEntityData" or "SpatialPrefabReferenceObjectData" ) )
		{
			if ( Ticks( fs, p, source, 0 ) is not { } tick ) continue;
			var says = new List<EbxObject>();
			foreach ( var e in events.Where( e => e.From == source && e.Out == tick.Out ) )
			{
				if ( e.To.Type == "SoundEntityData" && e.In == Start ) says.Add( e.To );
				// one of the selector's actions that are on; what a mission turns on stays off
				if ( e.To.Type == "PamRandomActionSelectorEntityData" && e.In == In )
					foreach ( var action in links.Where( l => l.From == e.To && l.To.Type == "PamSelectableActionEntityData" && l.To.Get<bool>( "Enabled", true ) ).Select( l => l.To ) )
						says.AddRange( events.Where( a => a.From == action && a.Out == Out && a.To.Type == "SoundEntityData" && a.In == Start ).Select( a => a.To ) );
			}
			if ( says.Count == 0 ) continue;
			var result = new Announcer { Name = prefab[(prefab.LastIndexOf( '/' ) + 1)..], Channel = tick.Gate.Channel, Radius = tick.Gate.Radius };
			result.Says = says.Select( Graph ).Where( g => g is not null ).ToArray(); if ( result.Says.Length == 0 ) return null;
			// the engine that the gate's own trigger starts
			if ( tick.Gate.Trigger is { } trigger && events.FirstOrDefault( e => e.From == trigger && e.Out == OnEnter && e.To.Type == "SoundEntityData" && e.In == Start ).To is { } hum ) { result.Hum = Graph( hum ); result.GateLocal = Centre( trigger, links ); }
			// where the sound stands: a locator here, or the place an inner prefab gives out
			var place = values.FirstOrDefault( v => v.To == says[0] && v.In == Transform_ ).From;
			if ( place?.Type == "LocatorEntityData" ) result.Local = Transforms.LinearTransform( place.Get<EbxObject>( "Transform" ) );
			else if ( place?.Type == "SpatialPrefabReferenceObjectData" ) result.Local = Transforms.LinearTransform( place.Get<EbxObject>( "BlueprintTransform" ) );
			else result.Local = Transforms.LinearTransform( says[0].Get<EbxObject>( "Transform" ) );
			return result;
		}
		// a sound an area trigger starts, perhaps only at some hours
		foreach ( var trigger in p.Objects.Where( o => o?.Type == "PamAreaTriggerData" && o.Get<bool>( "Enabled", true ) ) )
		{
			if ( events.FirstOrDefault( e => e.From == trigger && e.Out == OnEnter && e.To.Type == "SoundEntityData" && e.In == Start ).To is not { } sound || Graph( sound ) is not { } music ) continue;
			var result = new Announcer { Name = prefab[(prefab.LastIndexOf( '/' ) + 1)..], Hum = music, GateLocal = Centre( trigger, links ) };
			result.Radius = links.Where( l => l.From == trigger && l.To.Type == "SphereData" ).Select( l => l.To.Get<float>( "Radius" ) ).FirstOrDefault(); if ( result.Radius <= 0 ) continue;
			var place = values.FirstOrDefault( v => v.To == sound && v.In == Transform_ ).From;
			result.Local = place?.Type == "LocatorEntityData" ? Transforms.LinearTransform( place.Get<EbxObject>( "Transform" ) ) : Transforms.LinearTransform( sound.Get<EbxObject>( "Transform" ) );
			// the time of day switches it on: directly, or through one entity between (EventSync)
			foreach ( var w in p.Objects.Where( o => o?.Type == "TimeOfDaySwitchEntityData" ) )
				foreach ( var e in events.Where( e => e.From == w && (e.Out == TurnedOn || e.Out == TurnedOff) ) )
					if ( e.To == trigger && e.In == Enable || events.Any( f => f.From == e.To && f.To == trigger && f.In == Enable ) )
					{ float on = w.Get<float>( "On" ), off = w.Get<float>( "Off" ); result.Hours = e.Out == TurnedOn ? (on, off) : (off, on); }
			// what the sound gives out to the lights beside it
			if ( values.FirstOrDefault( v => v.From == sound && v.To.Type.Contains( "Light" ) ) is { From: not null } lit ) result.Pulse = unchecked( (uint)lit.Out );
			return result;
		}
		return null;
	}

	/// <summary>The middle of a trigger's sphere, in the prefab.</summary>
	static Matrix4x4 Centre( EbxObject trigger, List<(EbxObject From, int Out, EbxObject To, int In)> links )
	{
		var sphere = links.FirstOrDefault( l => l.From == trigger && l.To.Type == "SphereData" ).To;
		var at = sphere?["Position"] is EbxObject v ? new Vector3( Convert.ToSingle( v["x"] ), Convert.ToSingle( v["y"] ), Convert.ToSingle( v["z"] ) ) : Vector3.Zero;
		return Matrix4x4.CreateTranslation( at ) * Transforms.LinearTransform( trigger.Get<EbxObject>( "Transform" ) );
	}

	/// <summary>How often each channel ticks, seconds: a delay in the level that sends to the channel and restarts itself.</summary>
	public static Dictionary<string, float> Periods( FrostbiteFileSystem fs, string level )
	{
		var result = new Dictionary<string, float>( StringComparer.OrdinalIgnoreCase ); var read = new Dictionary<Guid, EbxPartition>();
		if ( fs.ReadEbx( level ) is not { Root: not null } p ) return result;
		EbxObject End( object pointer )
		{
			if ( pointer is not EbxPointer q ) return null; if ( q.Kind != EbxPointerKind.External ) return p.Resolve( q );
			if ( !read.TryGetValue( q.FileGuid, out var other ) ) read[q.FileGuid] = other = fs.ReadEbx( q.FileGuid );
			return other?.Objects.FirstOrDefault( o => o?.InstanceGuid == q.InstanceGuid );
		}
		var wires = p.Root.List( "EventConnections" ).OfType<EbxObject>().Select( c => (From: End( c["Source"] ), To: End( c["Target"] )) ).Where( c => c.From is not null && c.To is not null ).ToList();
		foreach ( var (from, to) in wires )
			if ( from.Type == "DelayEntityData" && to.Type == "SchematicChannelEntityData" && wires.Any( w => w.From == from && w.To == from ) && Named( fs, to["Channel"] ) is { } channel )
				result[channel] = from.Get<float>( "Delay" );
		return result;
	}
}
