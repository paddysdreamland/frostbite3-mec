using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

/// <summary>
/// What a prefab's own logic has running once it is loaded and seen. Its events go from thing to thing: coming into view, or a
/// comparison made at the start, starts a timeline or a rotation, some of them past a gate that a switch shuts. Only that much is
/// followed; what takes a player or a mission stays as it was saved.
/// </summary>
public sealed class PrefabLogic
{
	static readonly int OnVisible = PrefabWiring.Id( "OnVisible" ), OnTrue = PrefabWiring.Id( "OnTrue" ), OnFalse = PrefabWiring.Id( "OnFalse" ), In = PrefabWiring.Id( "In" ), Out = PrefabWiring.Id( "Out" ), Open = PrefabWiring.Id( "Open" ), Close = PrefabWiring.Id( "Close" ), Start = PrefabWiring.Id( "Start" ), Play = PrefabWiring.Id( "Play" ), Stop = PrefabWiring.Id( "Stop" ), Pause = PrefabWiring.Id( "Pause" );
	static readonly int Value = PrefabWiring.Id( "Value" ), Condition = PrefabWiring.Id( "Condition" );

	readonly EbxPartition p; readonly PrefabWiring wiring; readonly List<EbxObject> wires; readonly ILookup<EbxObject, EbxObject> events; readonly HashSet<int> running = new(); readonly Dictionary<int, bool> gates = new();

	public PrefabLogic( EbxPartition p, PrefabWiring wiring )
	{
		this.p = p; this.wiring = wiring; wires = p.Root.List( "PropertyConnections" ).OfType<EbxObject>().ToList();
		events = p.Root.List( "EventConnections" ).OfType<EbxObject>().Where( e => p.Resolve( e["Source"] ) is not null ).ToLookup( e => p.Resolve( e["Source"] ) );
		foreach ( var o in p.Objects ) if ( o is not null && (o.Type == "TimelineEntityData" && Set( o ).Get<bool>( "AutoPlay" ) || o.Type == "SimpleRotationEntityData" && Set( o ).Get<bool>( "AutoStart" )) ) running.Add( o.Index );
		foreach ( var o in p.Objects )
			if ( o?.Type == "CompareBoolEntityData" && (o.Get<bool>( "TriggerOnStart" ) || o.Get<bool>( "TriggerOnPropertyChange" ) && Bool( o ) != o.Get<bool>( "Bool" )) ) Send( o, Bool( o ) ? OnTrue : OnFalse, 0 );
		foreach ( var o in p.Objects ) if ( o?.Type == "VisibleAreaEntityData" ) Send( o, OnVisible, 0 );
	}

	/// <summary>Whether a timeline or a rotation of the prefab runs by itself.</summary>
	public bool Runs( EbxObject o ) => running.Contains( o.Index );

	EbxObject Set( EbxObject o ) => wiring?.Set( o ) ?? o;
	bool Bool( EbxObject compare ) => Held( compare, "Bool" ) as bool? ?? false;

	/// <summary>
	/// The value a field has: what a switch or a number in the prefab that is wired to it holds at the start, else what it was saved or
	/// set with. The fans that can be shut off have the end of their timeline wired so: one turn while on, the slowing down when off.
	/// </summary>
	public object Held( EbxObject o, string field ) => Wired( o, PrefabWiring.Id( field ), 0 ) ?? Set( o )[field];

	object Wired( EbxObject o, int field, int depth )
	{
		if ( depth > 6 ) return null;
		foreach ( var w in wires )
		{
			if ( Convert.ToInt32( w["TargetFieldId"] ) != field || p.Resolve( w["Target"] ) != o || p.Resolve( w["Source"] ) is not { } from ) continue;
			object v = from.Type switch
			{
				"BoolEntityData" or "FloatEntityData" => Wired( from, Value, depth + 1 ) ?? Set( from )["DefaultValue"],
				"ConditionalFloatEntityData" => Set( from )[(Wired( from, Condition, depth + 1 ) ?? Set( from )["Condition"]) is true ? "ValueIfTrue" : "ValueIfFalse"],
				"NotEntityData" => (Wired( from, In, depth + 1 ) ?? Set( from )["In"]) is bool b ? !b : null,
				_ => null,
			};
			if ( v is not null ) return v;
		}
		return null;
	}

	void Send( EbxObject from, int what, int depth )
	{
		if ( depth > 12 ) return;
		foreach ( var e in events[from] )
		{
			if ( Event( e["SourceEvent"] ) != what || p.Resolve( e["Target"] ) is not { } to ) continue; int id = Event( e["TargetEvent"] );
			switch ( to.Type )
			{
				case "TimelineEntityData": case "SimpleRotationEntityData": if ( id == Start || id == Play ) running.Add( to.Index ); else if ( id == Stop || id == Pause ) running.Remove( to.Index ); break;
				case "CompareBoolEntityData": if ( id == In ) Send( to, Bool( to ) ? OnTrue : OnFalse, depth + 1 ); break;
				case "EventGateEntityData": if ( id == Open ) gates[to.Index] = true; else if ( id == Close ) gates[to.Index] = false; else if ( id == In && (gates.TryGetValue( to.Index, out bool open ) ? open : to.Get<bool>( "Default", true )) ) Send( to, Out, depth + 1 ); break;
			}
		}
	}
	static int Event( object e ) => Convert.ToInt32( (e as EbxObject)?["Id"] ?? 0 );
}
