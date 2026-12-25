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
	/// The recording that goes with it: every feed is linked to a sound of its own, and the LMS world says which wave that plays.
	/// </summary>
	public string Wave;
	/// <summary>
	/// The patch that sound is played through: linearmedia_dualmono_2speaker for the advertisements, linearmediavip_dualmono_2speaker for the news,
	/// which is made to carry: it loses six decibels in a hundred metres where an advertisement loses fifty-five, and comes with an echo.
	/// </summary>
	public string Patch;
	/// <summary>How much quieter it gets when you do not look at the screen: 1 down to a tenth, 0 not at all.</summary>
	public float LookAway;
	public readonly HashSet<int> Districts = new();
	/// <summary>How long it lasts, for a film of the news programme.</summary>
	public double Seconds;
}

/// <summary>
/// What the city's screens show (Frostbite's linear media). Every screen listens to a channel, and which of the feeds plays on it is
/// decided for the whole city by the district the player is in: sums in the level's linearmediastream layer make on and off of the
/// district's number, hand those to the eight LMS worlds through their interfaces, and there comparisons start and stop the feeds.
/// This works those sums out for every district. The level's overrides (four areas of missions) and the story's flags are held at
/// what they are in free roam: no mission running, the opening done.
///
/// One channel (0) is the city's news, the same in every district: seventeen newscasts and speeches, one after another. A second after the
/// level has started a PamRandomActionSelector takes one of those whose condition holds, and the next as soon as it is over; when there is
/// none it asks again ten seconds later. The conditions are sums over missions and flags: with the opening done and nothing after it these
/// three are left: Kruger's first two speeches and the newscast from before the explosion. How it picks is traced in the user's dump
/// (0x1439581b0): those of the highest priority, evenly, and it does not remember the last, which can come again.
/// </summary>
public sealed class BillboardChannels
{
	public readonly List<BillboardFeed> Feeds = new();
	/// <summary>Sums that could not be followed.</summary>
	public readonly List<string> Unread = new();

	// hashes of event and field names
	const int OnTrue = -1433512622, OnFalse = -81881639, Play = 2089460481, Stop = 2089401213, IsLoaded = 815881976;
	internal const int SoundLink = 231353798, Wave = 2089277184, Away = -1835998671;   // "Sound", "Wave"; the third name is not known

	/// <summary>The films of the news programme that can be on now, by priority; when the first comes, and how long until it is asked for again when there is none.</summary>
	public readonly List<(BillboardFeed Feed, int Priority)> News = new();
	public float NewsBegins { get; private set; }
	public float NewsAgain { get; private set; }

	/// <summary>The programme's next film, null for none.</summary>
	public BillboardFeed NextNews( Random random )
	{
		if ( News.Count == 0 ) return null; int top = News.Max( n => n.Priority ); var those = News.Where( n => n.Priority == top ).ToList(); return those[random.Next( those.Count )].Feed;
	}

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
		var city = c.Wire( p ); var all = districts.Distinct().Order().ToList(); var starts = new List<(EbxObject World, int Input, BillboardFeed Feed)>();
		foreach ( var world in p.Objects.Where( o => o?.Type == "SubWorldReferenceObjectData" && o["BundleName"]?.ToString().Contains( "/lms", StringComparison.OrdinalIgnoreCase ) == true ) )
		{
			if ( fs.ReadEbx( world["BundleName"].ToString() ) is not { Root: not null } inner ) continue;
			var own = c.Wire( inner ); var feeds = own.Things.Where( o => o.Type == "LinearMediaBillboardFeedEntityData" ).Select( o => (o, new BillboardFeed { Channel = Convert.ToInt32( o["EmittingChannel"] ), Billboard = c.Name( o["LinearMediaBillboardAsset"] ), Loop = o.Get<bool>( "Loop" ) }) ).ToList();
			var set = PrefabWiring.FromWorld( inner );
			foreach ( var l in inner.Root.List( "LinkConnections" ).OfType<EbxObject>() )
				if ( Convert.ToInt32( l["SourceFieldId"] ) == SoundLink && c.End( inner, l["Source"] ) is { } from && feeds.FirstOrDefault( f => f.o == from ).Item2 is { } heard && c.End( inner, l["Target"] ) is { } sound && set?.GetValueOrDefault( sound.InstanceGuid ) is { } values )
				{
					heard.Patch = c.Name( sound["Sound"] ); heard.Wave = c.Name( values.GetValueOrDefault( Wave ) ); heard.LookAway = values.GetValueOrDefault( Away ) is float away ? away : 0;
				}
			foreach ( int d in all )
			{
				var given = city.Values.Where( v => v.To == world ).GroupBy( v => v.In ).ToDictionary( g => g.Key, g => c.True( city, g.First(), d, null ) );
				foreach ( var (o, feed) in feeds ) if ( c.Plays( own, o, d, given ) ) feed.Districts.Add( d );
			}
			c.Feeds.AddRange( feeds.Select( f => f.Item2 ).Where( f => f.Billboard is not null ) );
			foreach ( var e in own.Events ) if ( e.In == Play && e.From == own.Interface && e.From is not null && feeds.FirstOrDefault( f => f.o == e.To ).Item2 is { Billboard: not null } started ) starts.Add( (world, e.Out, started) );
		}
		c.ReadNews( p, city, starts ); c.read.Clear(); return c;
	}

	/// <summary>What the level's own selector can start in the LMS worlds, by way of their interfaces.</summary>
	void ReadNews( EbxPartition p, Wires city, List<(EbxObject World, int Input, BillboardFeed Feed)> starts )
	{
		foreach ( var l in p.Root.List( "LinkConnections" ).OfType<EbxObject>() )
		{
			if ( End( p, l["Source"] ) is not { Type: "PamRandomActionSelectorEntityData" } selector || End( p, l["Target"] ) is not { Type: "PamSelectableActionEntityData" } action ) continue;
			var those = city.Events.Where( e => e.From == action ).SelectMany( e => starts.Where( s => s.World == e.To && s.Input == e.In ) ).Select( s => s.Feed ).ToList(); if ( those.Count == 0 ) continue;
			if ( NewsAgain == 0 )
				foreach ( var delay in city.Events.Where( e => e.To == selector && e.From?.Type == "DelayEntityData" ).Select( e => e.From ) )
					if ( delay.Get<bool>( "AutoStart" ) ) NewsBegins = delay.Get<float>( "Delay" ); else if ( city.Events.Any( e => e.From == selector && e.To == delay ) ) NewsAgain = delay.Get<float>( "Delay" );
			bool on = city.Values.FirstOrDefault( v => v.To == action ) is { From: not null } v ? True( city, v, 0, null ) : action.Get<bool>( "Enabled" ); if ( !on ) continue;
			foreach ( var feed in those )
			{
				if ( Billboard.Read( fs, feed.Billboard ) is not { } film || BillboardVideo.Open( fs, film.Sizes[^1] ) is not { } video ) continue;
				feed.Seconds = video.Length; News.Add( (feed, Convert.ToInt32( action["Priority"] )) );
			}
		}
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
			case "PamMissionStatusEntityData": return End( null, o["Mission"] )?["Name"]?.ToString() == "Release" ? 1 : 0;   // the opening mission is done, none after it
			case "PamProgressionFlagEntityData": return 0;
			case "BoolEntityData": return w.Values.Any( v => v.To == o && v.In == 0 ) ? In( 0 ) : o.Get<bool>( "DefaultValue" ) ? 1 : 0;
			case "SharedDataEntityData": return o.Get<bool>( "BoolInput" ) ? 1 : 0;
			case "SubWorldReferenceObjectData" when output == IsLoaded: return 1;
			case "SyncedIntEntityData": case "SyncedBoolEntityData": return w.Values.FirstOrDefault( v => v.To == o ) is { From: { } through } x ? Value( w, through, x.Out, district, given, depth + 1 ) : 0;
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
						case "GreaterI": bools[r] = I( a ) > I( b ); break;
						case "LessI": bools[r] = I( a ) < I( b ); break;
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

/// <summary>
/// What is heard with a film, in all of the game's levels, missions included. A screen's film: each place that plays one links it to a
/// sound, whose wave it sets; two places can take different ones, and a film without any is silent wherever it plays. A cutscene
/// (PlayVideoEntityData): its voices are in the film, its music is not. The moment the film starts (OnPlay) starts a sound, and its end or a
/// skip stops that; all 29 do so, one through the start of a level of its own.
/// </summary>
public static class FilmSounds
{
	static readonly int OnPlay = unchecked((int)SoundGraph.Id( "OnPlay" )), Start = unchecked((int)SoundGraph.Start);

	/// <summary>By the film's name: the waves of a screen's film, or the sound patches a cutscene starts. Reads some 1,800 files, about a second.</summary>
	public static Dictionary<string, List<string>> Read( FrostbiteFileSystem fs )
	{
		var all = new Dictionary<string, List<string>>(); var files = new Dictionary<Guid, EbxPartition>();
		void Add( string film, string sound ) { if ( film is null || sound is null ) return; if ( !all.TryGetValue( film, out var those ) ) all[film] = those = new(); if ( !those.Contains( sound ) ) those.Add( sound ); }
		EbxPartition File( Guid g ) { if ( !files.TryGetValue( g, out var p ) ) files[g] = p = fs.ReadEbx( g ); return p; }
		string Name( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		EbxObject End( EbxPartition p, object v ) => v is not EbxPointer q ? null : q.Kind != EbxPointerKind.External ? p.Resolve( q ) : File( q.FileGuid )?.Objects.FirstOrDefault( o => o?.InstanceGuid == q.InstanceGuid );
		static int Id( object o ) => o is EbxObject e ? Convert.ToInt32( e["Id"] ?? 0 ) : Convert.ToInt32( o ?? 0 );
		foreach ( var level in fs.EbxRootType.Where( x => x.Value is "SubWorldData" or "LevelData" or "SpatialPrefabBlueprint" or "WorldPartData" && x.Key.StartsWith( "levels/" ) ).Select( x => x.Key ).Order() )
		{
			if ( fs.ReadEbx( level ) is not { Root: { } root } p ) continue; Dictionary<Guid, Dictionary<int, object>> set = null;
			foreach ( var l in root.List( "LinkConnections" ).OfType<EbxObject>().Where( l => Convert.ToInt32( l["SourceFieldId"] ) == BillboardChannels.SoundLink ) )
			{
				if ( End( p, l["Source"] ) is not { Type: "LinearMediaBillboardFeedEntityData" } feed || End( p, l["Target"] ) is not { } sound ) continue;
				set ??= PrefabWiring.FromWorld( p ); if ( set?.GetValueOrDefault( sound.InstanceGuid ) is { } values ) Add( Name( feed["LinearMediaBillboardAsset"] ), Name( values.GetValueOrDefault( BillboardChannels.Wave ) ) );
			}
			foreach ( var e in root.List( "EventConnections" ).OfType<EbxObject>().Where( e => Id( e["SourceEvent"] ) == OnPlay && Id( e["TargetEvent"] ) == Start ) )
			{
				if ( End( p, e["Source"] ) is not { Type: "PlayVideoEntityData" } video || End( p, e["Target"] ) is not { } heard ) continue; var film = Name( video["Movie"] );
				if ( heard.Type == "SoundEntityData" ) { Add( film, Name( heard["Sound"] ) ); continue; }
				// a level of its own that is started: what its interface hands on
				if ( heard.Type != "SubWorldReferenceObjectData" || fs.ReadEbx( heard["BundleName"]?.ToString() ?? "" ) is not { Root: not null } inner ) continue;
				foreach ( var i in inner.Root.List( "EventConnections" ).OfType<EbxObject>().Where( i => Id( i["SourceEvent"] ) == Start && Id( i["TargetEvent"] ) == Start && End( inner, i["Source"] )?.Type == "InterfaceDescriptorData" ) )
					if ( End( inner, i["Target"] ) is { Type: "SoundEntityData" } sound ) Add( film, Name( sound["Sound"] ) );
			}
		}
		return all;
	}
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
