using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>One thing that can play on a channel, and the map's districts it does so in.</summary>
public sealed class BillboardFeed
{
	public int Channel;
	/// <summary>The LMSBillboardAsset it plays.</summary>
	public string Billboard;
	public bool Loop;
	/// <summary>
	/// The recording that goes with it: every feed is linked to a sound of its own (linearmedia_dualmono_2speaker), and the LMS
	/// world says which wave that plays.
	/// </summary>
	public string Wave;
	/// <summary>How much quieter it gets when you do not look at the screen: 1 down to a tenth, 0 not at all.</summary>
	public float LookAway;
	public readonly HashSet<int> Districts = new();
}

/// <summary>
/// What the city's screens show (Frostbite's linear media). Every screen listens to a channel, and which of the feeds plays on it is
/// decided for the whole city by the district the player is in: sums in the level's linearmediastream layer make on and off of the
/// district's number, hand those to the eight LMS worlds through their interfaces, and there comparisons start and stop the feeds.
/// This works those sums out for every district. The level's overrides (four areas of missions) and the story's flags are held at
/// what they are in free roam: no mission running, the opening done.
/// </summary>
public sealed class BillboardChannels
{
	public readonly List<BillboardFeed> Feeds = new();
	/// <summary>Sums that could not be followed.</summary>
	public readonly List<string> Unread = new();

	// hashes of event and field names
	const int OnTrue = -1433512622, OnFalse = -81881639, Play = 2089460481, Stop = 2089401213;
	const int SoundLink = 231353798, Wave = 2089277184, Away = -1835998671;   // "Sound", "Wave"; the third name is not known

	/// <summary>Which billboard a channel shows in a district, if any.</summary>
	public BillboardFeed On( int channel, int district ) => Feeds.FirstOrDefault( f => f.Channel == channel && f.Districts.Contains( district ) );

	/// <summary>Things that are wired to each other.</summary>
	sealed class Wires
	{
		public readonly List<(EbxObject From, int Out, EbxObject To, int In)> Values = new(), Events = new();
		public EbxObject Interface;
		public List<EbxObject> Things = new();
	}

	readonly FrostbiteFileSystem fs; readonly Dictionary<Guid, EbxPartition> read = new();
	BillboardChannels( FrostbiteFileSystem fs ) => this.fs = fs;

	public static BillboardChannels Read( FrostbiteFileSystem fs, string level, IEnumerable<int> districts )
	{
		var c = new BillboardChannels( fs ); if ( fs.ReadEbx( level ) is not { Root: not null } p ) return c;
		var city = c.Wire( p ); var all = districts.Distinct().Order().ToList();
		foreach ( var world in p.Objects.Where( o => o?.Type == "SubWorldReferenceObjectData" && o["BundleName"]?.ToString().Contains( "/lms", StringComparison.OrdinalIgnoreCase ) == true ) )
		{
			if ( fs.ReadEbx( world["BundleName"].ToString() ) is not { Root: not null } inner ) continue;
			var own = c.Wire( inner ); var feeds = own.Things.Where( o => o.Type == "LinearMediaBillboardFeedEntityData" ).Select( o => (o, new BillboardFeed { Channel = Convert.ToInt32( o["EmittingChannel"] ), Billboard = c.Name( o["LinearMediaBillboardAsset"] ), Loop = o.Get<bool>( "Loop" ) }) ).ToList();
			var set = PrefabWiring.FromWorld( inner );
			foreach ( var l in inner.Root.List( "LinkConnections" ).OfType<EbxObject>() )
				if ( Convert.ToInt32( l["SourceFieldId"] ) == SoundLink && c.End( inner, l["Source"] ) is { } from && feeds.FirstOrDefault( f => f.o == from ).Item2 is { } heard && c.End( inner, l["Target"] ) is { } sound && set?.GetValueOrDefault( sound.InstanceGuid ) is { } values )
				{
					heard.Wave = c.Name( values.GetValueOrDefault( Wave ) ); heard.LookAway = values.GetValueOrDefault( Away ) is float away ? away : 0;
				}
			foreach ( int d in all )
			{
				var given = city.Values.Where( v => v.To == world ).GroupBy( v => v.In ).ToDictionary( g => g.Key, g => c.True( city, g.First(), d, null ) );
				foreach ( var (o, feed) in feeds ) if ( c.Plays( own, o, d, given ) ) feed.Districts.Add( d );
			}
			c.Feeds.AddRange( feeds.Select( f => f.Item2 ).Where( f => f.Billboard is not null ) );
		}
		c.read.Clear(); return c;
	}

	string Name( object pointer ) => pointer is EbxPointer { Kind: EbxPointerKind.External } p && fs.EbxByGuid.TryGetValue( p.FileGuid, out var n ) ? n : null;
	EbxPartition File( Guid g ) { if ( !read.TryGetValue( g, out var p ) ) read[g] = p = fs.ReadEbx( g ); return p; }

	EbxObject End( EbxPartition p, object pointer ) => pointer is not EbxPointer q ? null : q.Kind != EbxPointerKind.External ? p.Resolve( q ) : File( q.FileGuid )?.Objects.FirstOrDefault( o => o?.InstanceGuid == q.InstanceGuid );

	Wires Wire( EbxPartition p )
	{
		EbxObject End( object pointer ) => this.End( p, pointer );
		static int Id( object o ) => o is EbxObject e ? Convert.ToInt32( e["Id"] ?? 0 ) : Convert.ToInt32( o ?? 0 );
		var w = new Wires { Interface = p.Resolve( p.Root["Interface"] ) };
		foreach ( var v in p.Root.List( "PropertyConnections" ).OfType<EbxObject>() ) w.Values.Add( (End( v["Source"] ), Id( v["SourceFieldId"] ), End( v["Target"] ), Id( v["TargetFieldId"] )) );
		foreach ( var v in p.Root.List( "EventConnections" ).OfType<EbxObject>() ) w.Events.Add( (End( v["Source"] ), Id( v["SourceEvent"] ), End( v["Target"] ), Id( v["TargetEvent"] )) );
		foreach ( var part in p.Objects.Where( o => o?.Type == "WorldPartReferenceObjectData" && !o.Get<bool>( "Excluded" ) ).Select( o => o["Blueprint"] ).OfType<EbxPointer>() )
			if ( part.Kind == EbxPointerKind.External && File( part.FileGuid ) is { } layer ) w.Things.AddRange( layer.Objects.Where( o => o is not null ) );
		w.Things.AddRange( p.Objects.Where( o => o is not null ) );
		return w;
	}

	bool Plays( Wires w, EbxObject feed, int district, Dictionary<int, bool> given )
	{
		bool on = feed.Get<bool>( "StartOnLoad" );
		foreach ( var e in w.Events.Where( e => e.To == feed && e.From?.Type == "CompareBoolEntityData" ) )
		{
			var fed = w.Values.FirstOrDefault( v => v.To == e.From ); bool value = fed.From is not null ? True( w, fed, district, given ) : e.From.Get<bool>( "Bool" );
			if ( e.Out != (value ? OnTrue : OnFalse) ) continue;
			if ( e.In == Play ) on = true; else if ( e.In == Stop ) on = false;
		}
		return on;
	}

	bool True( Wires w, (EbxObject From, int Out, EbxObject To, int In) wire, int district, Dictionary<int, bool> given ) => Value( w, wire.From, wire.Out, district, given, 0 ) != 0;

	/// <summary>What comes out of a thing in a district, on and off as 1 and 0.</summary>
	int Value( Wires w, EbxObject o, int output, int district, Dictionary<int, bool> given, int depth )
	{
		if ( o is null || depth > 32 ) return 0;
		if ( o == w.Interface ) return given?.GetValueOrDefault( output ) == true ? 1 : 0;
		int In( int input ) => w.Values.FirstOrDefault( v => v.To == o && v.In == input ) is { From: { } from } v ? Value( w, from, v.Out, district, given, depth + 1 ) : 0;
		switch ( o.Type )
		{
			case "PamMapDistrictTrackerEntityData": return district;
			case "PamMissionStatusEntityData": return 1;   // the opening mission is done
			case "PamProgressionFlagEntityData": return 0;
			case "BoolEntityData": return w.Values.Any( v => v.To == o && v.In == 0 ) ? In( 0 ) : o.Get<bool>( "DefaultValue" ) ? 1 : 0;
			case "SharedDataEntityData": return o.Get<bool>( "BoolInput" ) ? 1 : 0;
			case "SyncedIntEntityData": return w.Values.FirstOrDefault( v => v.To == o ) is { From: { } through } x ? Value( w, through, x.Out, district, given, depth + 1 ) : 0;
			case "MathEntityData":
			{
				var ints = new Dictionary<int, int>(); var bools = new Dictionary<int, bool>();   // two sets of registers
				foreach ( var i in (o["Assembly"] as EbxObject)?.List( "Instructions" ).OfType<EbxObject>() ?? [] )
				{
					int a = Convert.ToInt32( i["Param1"] ), b = Convert.ToInt32( i["Param2"] ), r = Convert.ToInt32( i["Result"] );
					int I( int n ) => ints.GetValueOrDefault( n ); bool B( int n ) => bools.GetValueOrDefault( n );
					switch ( i["Code"]?.ToString().Replace( "MathOpCode_", "" ) )
					{
						case "InputI": ints[r] = In( a ); break;
						case "InputB": bools[r] = In( a ) != 0; break;
						case "ConstI": ints[r] = a; break;
						case "EqI": bools[r] = I( a ) == I( b ); break;
						case "NeqI": bools[r] = I( a ) != I( b ); break;
						case "OrB": bools[r] = B( a ) || B( b ); break;
						case "AndB": bools[r] = B( a ) && B( b ); break;
						case "NotB": bools[r] = !B( a ); break;
						case "Return": return bools.TryGetValue( r, out var yes ) ? yes ? 1 : 0 : I( r );
						case var other: Note( $"{other} in a sum" ); return 0;
					}
				}
				return 0;
			}
			default: Note( o.Type ); return 0;
		}
	}

	void Note( string what ) { if ( !Unread.Contains( what ) ) Unread.Add( what ); }
}

/// <summary>A billboard: a film in several sizes, largest first (LMSBillboardAsset).</summary>
public sealed class Billboard
{
	public string Name; public readonly List<ulong> Sizes = new();

	public static Billboard Read( FrostbiteFileSystem fs, string name )
	{
		if ( name is null || fs.ReadEbx( name ) is not { Root: { } root } p ) return null;
		var b = new Billboard { Name = name };
		foreach ( var r in root.List( "Resources" ) )
			if ( (r as EbxObject ?? p.Resolve( r ))?["Resource"] is EbxResourceRef { ResRid: var id } && fs.ResByRid.ContainsKey( id ) ) b.Sizes.Add( id );
		return b.Sizes.Count > 0 ? b : null;
	}
}
