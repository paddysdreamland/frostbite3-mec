using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Frostbite3.Formats;

/// <summary>What whoever places a prefab hands down to it: values for its interface, channels for its screens, and whether it counts as static and shown.</summary>
/// <param name="Variation">The ObjectVariation (name hash) a reference to the prefab gave it: what is inside wears it unless it names its own (0: none).</param>
public readonly record struct PlacedWith( Dictionary<int, object> Values, Dictionary<int, int> Shown, bool Loose, bool Hidden, Dictionary<Guid, Dictionary<int, object>> World = null, Carrier Carrier = null, uint Variation = 0 );

/// <summary>
/// What a prefab's interface sets on the things in it. A prefab names values that can be given to it, has its own for some, and
/// its connections carry them into fields of its things: how bright a lamp is and which hours it is lit, the colour variation a prop
/// wears, the channel a screen shows, which way a camera looks, what is switched off. Whoever places it may give others - another
/// prefab, or the world, which does it for 2,700 things. The outermost value wins; a field nothing reaches keeps the number it
/// was saved with, which is often not what the game shows. Fields go by the hash of their name.
/// </summary>
public sealed class PrefabWiring
{
	public static int Id( string name ) => names.GetOrAdd( name, static n => { uint h = 5381; foreach ( var c in n ) h = (h * 33) ^ (byte)c; return (int)h; } );
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> names = new();
	static readonly int Channel = Id( "ReceivingChannel" ); const int OnTo = 586049444;   // a screen's link to the thing it shows on
	// switches any placed thing has, whether or not it was saved with them
	static readonly (string Name, int Id)[] Switches = new[] { "Excluded", "Visible", "Enabled" }.Select( n => (n, Id( n )) ).ToArray();

	readonly Dictionary<EbxObject, Dictionary<int, object>> given = new(); readonly Dictionary<EbxObject, Dictionary<int, int>> links = new(); readonly Dictionary<int, int> channels = new(), groups = new();

	/// <summary>The channel a thing shows, if it is a screen.</summary>
	public int? ChannelOf( EbxObject o ) => channels.TryGetValue( o.Index, out int c ) ? c : null;
	/// <summary>The light group whose hours a lamp's own glow keeps, 0 for none: the same the light in it has.</summary>
	public int GroupOf( EbxObject o ) => groups.GetValueOrDefault( o.Index );
	public Dictionary<int, object> GivenTo( EbxObject o ) => given.GetValueOrDefault( Own( o ) );
	public Dictionary<int, int> ShownOn( EbxObject o ) => links.GetValueOrDefault( Own( o ) );
	readonly EbxPartition partition; EbxObject Own( EbxObject o ) => partition.Objects[o.Index];
	PrefabWiring( EbxPartition p ) => partition = p;

	/// <summary>Null when nothing is set from outside.</summary>
	public static PrefabWiring Read( EbxPartition p, PlacedWith with )
	{
		var w = new PrefabWiring( p ); var face = p.Resolve( p.Root["Interface"] ); var values = Values( p, face, with.Values );
		foreach ( var c in p.Root.List( "PropertyConnections" ).OfType<EbxObject>() )
			if ( p.Resolve( c["Source"] ) is { } from && p.Resolve( c["Target"] ) is { } to && Value( p, from, face, values, Convert.ToInt32( c["SourceFieldId"] ) ) is { } v ) w.Give( to, Convert.ToInt32( c["TargetFieldId"] ), v );
		if ( with.World is not null ) foreach ( var o in p.Objects ) if ( o is not null && with.World.TryGetValue( o.InstanceGuid, out var set ) ) foreach ( var (field, v) in set ) w.Give( o, field, v );

		foreach ( var l in p.Root.List( "LinkConnections" ).OfType<EbxObject>() )
		{
			var screen = p.Resolve( l["Source"] ); var on = p.Resolve( l["Target"] ); if ( screen is null || on is null ) continue;
			int link = Convert.ToInt32( l["SourceFieldId"] ), into = Convert.ToInt32( l["TargetFieldId"] ), channel;
			if ( screen == face && with.Shown?.TryGetValue( link, out channel ) == true ) { }
			else if ( screen.Type == "LinearMediaBillboardClientEntityData" && link == OnTo && w.Set( screen ) is var set && set.Get<bool>( "EnabledOnStartup", true ) ) channel = Convert.ToInt32( set["ReceivingChannel"] );
			else continue;
			if ( into == 0 ) w.channels[on.Index] = channel;
			else { if ( !w.links.TryGetValue( on, out var parts ) ) w.links[on] = parts = new(); parts[into] = channel; }
		}
		w.Glows();
		return w.given.Count + w.links.Count + w.channels.Count + w.groups.Count > 0 ? w : null;
	}

	/// <summary>
	/// Fittings that glow by the hour. A BatchGroupListenerEntityData gives how much a light group is on to a
	/// ShaderParameterEntityData, which is linked to the fitting and sets a value of its shader, EmissiveDimmer.
	/// </summary>
	void Glows()
	{
		EbxObject[] dimmers = null;
		foreach ( var o in partition.Objects ) if ( o?.Type == "ShaderParameterEntityData" && unchecked( (uint)Convert.ToInt64( o["ParameterHandle"] ) ) == Dimmer ) dimmers = [.. dimmers ?? [], o];
		if ( dimmers is null ) return;
		foreach ( var dimmer in dimmers )
		{
			EbxObject listener = null;
			foreach ( var c in partition.Root.List( "PropertyConnections" ).OfType<EbxObject>() ) if ( partition.Resolve( c["Target"] ) == dimmer && partition.Resolve( c["Source"] ) is { Type: "BatchGroupListenerEntityData" } from ) listener = Set( from );
			if ( listener is null || !listener.Get<bool>( "Enabled", true ) || Convert.ToInt32( listener["GroupID"] ) is var group && group == 0 ) continue;
			foreach ( var l in partition.Root.List( "LinkConnections" ).OfType<EbxObject>() ) if ( partition.Resolve( l["Target"] ) == dimmer && partition.Resolve( l["Source"] ) is { } lamp ) groups[lamp.Index] = group;
		}
	}
	const uint Dimmer = 1336532516;   // "emissivedimmer": shader values go by the hash of their name in small letters

	void Give( EbxObject to, int field, object value )
	{
		if ( !given.TryGetValue( to, out var fields ) ) given[to] = fields = new();
		fields[field] = value;
	}

	/// <summary>What a world gives the things in its layers: the connections are the world's own, their ends in the layers' files.</summary>
	public static Dictionary<Guid, Dictionary<int, object>> FromWorld( EbxPartition p )
	{
		Dictionary<Guid, Dictionary<int, object>> result = null; if ( p.Root is null ) return null;
		var face = p.Resolve( p.Root["Interface"] ); var values = Values( p, face, null );
		foreach ( var c in p.Root.List( "PropertyConnections" ).OfType<EbxObject>() )
		{
			if ( c["Target"] is not EbxPointer { Kind: EbxPointerKind.External } to || p.Resolve( c["Source"] ) is not { } from || Value( p, from, face, values, Convert.ToInt32( c["SourceFieldId"] ) ) is not { } v ) continue;
			result ??= new(); if ( !result.TryGetValue( to.InstanceGuid, out var fields ) ) result[to.InstanceGuid] = fields = new();
			fields[Convert.ToInt32( c["TargetFieldId"] )] = v;
		}
		return result;
	}

	static Dictionary<int, object> Values( EbxPartition p, EbxObject face, Dictionary<int, object> from )
	{
		var values = new Dictionary<int, object>();
		foreach ( var f in face?.List( "Fields" ).Select( f => f as EbxObject ?? p.Resolve( f ) ) ?? [] )
			if ( f is not null && Convert.ToInt32( f["Id"] ) is var id && ((from is not null && from.TryGetValue( id, out var set ) ? set : null) ?? Parse( f["Value"]?.ToString(), f["ValueRef"] )) is { } v ) values[id] = v;
		return values;
	}

	static object Value( EbxPartition p, EbxObject from, EbxObject face, Dictionary<int, object> values, int field )
	{
		if ( from == face ) return values.GetValueOrDefault( field );
		return null;
	}

	/// <summary>A value as an interface writes it: its type, then the number or numbers.</summary>
	static object Parse( string text, object reference )
	{
		if ( reference is EbxPointer { Kind: EbxPointerKind.External } ) return reference;
		if ( string.IsNullOrEmpty( text ) || text.IndexOf( ' ' ) is var gap && gap < 0 ) return null;
		string rest = text[(gap + 1)..]; var inv = CultureInfo.InvariantCulture;
		switch ( text[..gap] )
		{
			case "Boolean": return rest.Equals( "True", StringComparison.OrdinalIgnoreCase );
			case "Int32": return int.TryParse( rest, NumberStyles.Integer, inv, out int i ) ? i : null;
			case "Uint32": return uint.TryParse( rest, NumberStyles.Integer, inv, out uint u ) ? u : null;
			case "Float32": return float.TryParse( rest, NumberStyles.Float, inv, out float f ) ? f : null;
			case "Vec2": case "Vec3": case "Vec4": case "LinearTransform":
			{
				var n = rest.Split( ['(', ')', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).Select( x => float.TryParse( x, NumberStyles.Float, inv, out float v ) ? v : float.NaN ).ToArray(); if ( n.Any( float.IsNaN ) ) return null;
				static EbxObject Vector( ReadOnlySpan<float> v ) { var o = new EbxObject { Type = "Vec" + v.Length }; for ( int k = 0; k < v.Length; k++ ) o.Fields["xyzw"[k].ToString()] = v[k]; return o; }
				if ( n.Length is 2 or 3 or 4 ) return Vector( n ); if ( n.Length != 12 ) return null;
				var t = new EbxObject { Type = "LinearTransform" }; string[] rows = ["right", "up", "forward", "trans"]; for ( int k = 0; k < 4; k++ ) t.Fields[rows[k]] = Vector( n.AsSpan( k * 3, 3 ) );
				return t;
			}
			default: return null;
		}
	}

	/// <summary>The thing with what is set on it. The file's own stays as it is.</summary>
	public EbxObject Set( EbxObject o )
	{
		if ( !given.TryGetValue( o, out var set ) ) return o;
		EbxObject copy = null;
		void Put( string name, object v ) { if ( copy is null ) { copy = new EbxObject { Type = o.Type, InstanceGuid = o.InstanceGuid, Index = o.Index }; foreach ( var f in o.Fields ) copy.Fields[f.Key] = f.Value; } copy.Fields[name] = v; }
		foreach ( var (name, was) in o.Fields ) if ( set.TryGetValue( Id( name ), out var v ) && Fit( v, was ) is { } fitting ) Put( name, fitting );
		foreach ( var (name, id) in Switches ) if ( set.TryGetValue( id, out var v ) && v is bool ) Put( name, v );
		return copy ?? o;
	}

	static object Fit( object v, object was ) => was switch
	{
		null => v,
		bool => v as bool?,
		int => v switch { int i => i, uint u => (int)u, float f => (int)f, _ => null },
		uint => v switch { uint u => u, int i => (uint)i, _ => null },
		byte => v switch { int i => (byte)i, uint u => (byte)u, _ => null }, sbyte => v switch { int i => (sbyte)i, uint u => (sbyte)u, _ => null },
		short => v switch { int i => (short)i, uint u => (short)u, _ => null }, ushort => v switch { int i => (ushort)i, uint u => (ushort)u, _ => null },
		float => v switch { float f => f, int i => (float)i, uint u => (float)u, _ => null },
		EbxPointer => v as EbxPointer?,
		EbxObject o => v is EbxObject given && given.Fields.Count == o.Fields.Count ? given : null,
		_ => null,
	};
}
