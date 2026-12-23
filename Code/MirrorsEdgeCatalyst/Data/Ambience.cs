using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;
using Frostbite3.Formats;

/// <summary>A volume something applies in: a box, a sphere, or an outline with a height. World metres.</summary>
public sealed class AmbienceShape
{
	public Matrix4x4 Transform = Matrix4x4.Identity; public Vector3 HalfExtents;   // a box
	public float Radius;                                                            // a sphere
	public Vector3[] Outline; public float Height;                                  // an outline, its points' lowest height upwards
	Matrix4x4 inverse; bool ready; float bottom;

	/// <summary>The point of the volume nearest to another; the point itself inside.</summary>
	public Vector3 Nearest( Vector3 p )
	{
		if ( !ready ) { Matrix4x4.Invert( Transform, out inverse ); bottom = Outline?.Min( o => o.Y ) ?? 0; ready = true; }
		if ( Outline is not null )
		{
			float y = Math.Clamp( p.Y, bottom, bottom + MathF.Max( Height, 0 ) );
			if ( Inside( p.X, p.Z ) ) return new( p.X, y, p.Z );
			var best = Vector2.Zero; float least = float.MaxValue; var at = new Vector2( p.X, p.Z );
			for ( int i = 0; i < Outline.Length; i++ )
			{
				var a = new Vector2( Outline[i].X, Outline[i].Z ); var d = new Vector2( Outline[(i + 1) % Outline.Length].X, Outline[(i + 1) % Outline.Length].Z ) - a;
				var q = a + d * Math.Clamp( Vector2.Dot( at - a, d ) / MathF.Max( d.LengthSquared(), 1e-6f ), 0, 1 ); float far = Vector2.DistanceSquared( q, at );
				if ( far < least ) { least = far; best = q; }
			}
			return new( best.X, y, best.Y );
		}
		if ( Radius > 0 ) { var d = p - Transform.Translation; return d.Length() <= Radius ? p : Transform.Translation + Vector3.Normalize( d ) * Radius; }
		return Vector3.Transform( Vector3.Clamp( Vector3.Transform( p, inverse ), -HalfExtents, HalfExtents ), Transform );
	}

	/// <summary>Whether a place lies within the outline seen from above.</summary>
	public bool Inside( float x, float z )
	{
		bool inside = false;
		for ( int i = 0, j = Outline.Length - 1; i < Outline.Length; j = i++ )
			if ( Outline[i].Z > z != Outline[j].Z > z && x < (Outline[j].X - Outline[i].X) * (z - Outline[i].Z) / (Outline[j].Z - Outline[i].Z) + Outline[i].X ) inside = !inside;
		return inside;
	}

	public static AmbienceShape From( EbxObject o, Matrix4x4 parent ) => o?.Type switch
	{
		"OBBData" => new() { Transform = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent, HalfExtents = V( o["HalfExtents"] ) },
		"SphereData" => new() { Transform = Matrix4x4.CreateTranslation( Vector3.Transform( V( o["Position"] ), parent ) ), Radius = o.Get<float>( "Radius" ) },
		"VolumeVectorShapeData" when o.List( "Points" ) is { Count: >= 3 } points => new() { Outline = points.Select( x => Vector3.Transform( V( x ), parent ) ).ToArray(), Height = o.Get<float>( "Height" ) },
		_ => null,
	};

	static Vector3 V( object o ) => o is EbxObject v ? new( v.Get<float>( "x" ), v.Get<float>( "y" ), v.Get<float>( "z" ) ) : Vector3.Zero;
}

/// <summary>What makes an area heard now: hours of the day, a district of the map, both, or always.</summary>
public sealed class AmbienceRule
{
	/// <summary>Seconds of the day it comes in and goes out, and how long each takes. Null: at any hour.</summary>
	public (float On, float Off, float FadeIn, float FadeOut)? Hours;
	/// <summary>The map's area number: 0 Anchor, 1 Downtown, 2 The View, 3 Rezoning. Null: everywhere.</summary>
	public int? District;
	/// <summary>Seconds a change of district takes.</summary>
	public float Glide;
	/// <summary>Which of the room mixer's outputs it follows, if any.</summary>
	public RoomPart Room;

	public float At( float seconds, int district, RoomSense room = null )
	{
		if ( District is { } d && d != district ) return 0;
		if ( Room != RoomPart.None ) return room?.Of( Room ) ?? 0;
		if ( Hours is not { } h ) return 1;
		static float Since( float from, float now ) => (now - from + 86400) % 86400;
		float on = Since( h.On, seconds ), length = Since( h.On, h.Off );
		return on < length ? (h.FadeIn > 0 ? Math.Clamp( on / h.FadeIn, 0, 1 ) : 1) : h.FadeOut > 0 ? Math.Clamp( 1 - (on - length) / h.FadeOut, 0, 1 ) : 0;
	}
}

public enum RoomPart { None, Small, Large, Hall, Vent, Inside, SmallOrLarge }

/// <summary>
/// What kind of room the listener is in, as the game tells from rays (audioenvironmentraycast_pf) and its mixer soundarea_mixer
/// makes sounds of. Rays, thresholds and levels are the game's.
/// </summary>
public sealed class RoomSense
{
	/// <summary>
	/// Degrees to the side, degrees up, and what a ray counts for. The game sends eight from the camera: at 45 and 135 degrees to
	/// either side, level and 45 degrees up. Its level four turn with the view, so that one slipping out through a gap changed the room
	/// when all you did was look around (user report 2026-12-16). Here sixteen that stay where they are count for those four: what
	/// they would find on average, whichever way you look. That is ours.
	/// </summary>
	public static readonly (float Side, float Up, float Weight)[] Rays = [.. Enumerable.Range( 0, 16 ).Select( i => (i * 22.5f, 0f, 0.25f) ), (-45, 45, 1), (45, 45, 1), (-135, 45, 1), (135, 45, 1)];
	public const float Length = 40;
	/// <summary>The sound number of air ducts.</summary>
	public const int Duct = 21;

	/// <summary>0 in the open, 1 in a room ("Indooriness").</summary>
	public float Enclosed { get; private set; }
	/// <summary>Metres to the walls, of those rays that find one.</summary>
	public float Distance { get; private set; }
	float small, large, hall, duct, ductAsked; bool started;

	static float Scale( float x, float from, float to, float a, float b ) => a + (b - a) * Math.Clamp( (x - from) / (to - from), 0, 1 );

	/// <param name="hits">per ray: metres, or negative for nothing found; and whether it found a duct</param>
	/// <param name="ductBelow">a duct is what is underfoot</param>
	/// <param name="area">the kind of the area around the listener: 1 a room, -1 the open whatever the rays say, 0 neither</param>
	public void Update( ReadOnlySpan<(float Distance, bool Duct)> hits, bool ductBelow, float area, float passed )
	{
		// That the nearer the walls the more of a room it is, over a ray's length, is ours: the game has the share of rays that hit as
		// a value of its own beside this one, and a street between towers would be a room by that.
		float near = 0, sum = 0, ducts = 0, found = 0, all = 0;
		for ( int i = 0; i < hits.Length; i++ ) { var (d, isDuct) = hits[i]; float w = Rays[i].Weight; all += w; if ( d < 0 ) continue; found += w; sum += d * w; near += (1 - Math.Clamp( d / Length, 0, 1 )) * w; if ( isDuct ) ducts += w; }
		float enclosed = Math.Clamp( near / all + area, 0, 1 ), distance = found > 0 ? sum / found : 0;
		ductAsked = ducts / all * (ductBelow ? 1 : 0.5f);
		// half a second, as the mixer takes to turn the outdoors down
		float k = started ? 1 - MathF.Exp( -passed / 0.25f ) : 1; started = true;
		Enclosed += (enclosed - Enclosed) * k; Distance += (distance - Distance) * k; duct += Math.Clamp( ductAsked - duct, -2 * passed, 2 * passed );

		// small to 3 metres, large from 5 to 10, a hall from 15
		float a = Scale( Distance, 3, 5, 0, MathF.PI / 2 ), b = Scale( Distance, 10, 15, 0, MathF.PI / 2 );
		small = MathF.Cos( a ); large = MathF.Sin( a ) * MathF.Cos( b ); hall = MathF.Sin( b );
	}

	public float Of( RoomPart part )
	{
		float inside = Scale( Enclosed, 0.5f, 0.8f, 0, 1 );
		return part switch { RoomPart.Small => small * inside, RoomPart.Large => large * inside, RoomPart.Hall => hall * inside, RoomPart.SmallOrLarge => Math.Clamp( (small + large) * inside, 0, 1 ), RoomPart.Inside => inside, RoomPart.Vent => Scale( Enclosed, 0.5f, 1, 0, duct ), _ => 1 };
	}

	/// <summary>What is left of the outdoors: down to 12 dB less, and nothing above 400 Hz.</summary>
	public float OutdoorDecibels => -12 * Enclosed;
	public float OutdoorCut => 24000 * MathF.Pow( 400f / 24000, Enclosed );
}

/// <summary>
/// An ambience and where it is heard (SoundAreaEntityData). Higher priorities come first, and what they take up is no longer there
/// for the ones below.
/// </summary>
public sealed class AmbienceArea
{
	/// <summary>Kind: 1 a room, -1 the open, 0 neither.</summary>
	public int Priority, Kind;
	/// <summary>The least share it keeps however little the areas above have left (MinRelevanceBudget).</summary>
	public float Floor;
	/// <summary>What is heard in it. Null for one that only says what kind of place it is, or only has sounds far off.</summary>
	public AmbientSound Sound;
	public string Layer; public float Perimeter; public string Falloff; public bool IgnoreVertical;
	public readonly List<AmbienceShape> Shapes = new();   // none: everywhere
	public AmbienceRule Rule = new();
	public List<DistantSound> Distant;

	/// <summary>How far inside a place is: 1 within, 0 a perimeter's width outside.</summary>
	public float Presence( Vector3 at, out Vector3 nearest )
	{
		nearest = at; if ( Shapes.Count == 0 ) return 1;
		float least = float.MaxValue;
		foreach ( var s in Shapes )
		{
			var n = s.Nearest( at ); var d = n - at; if ( IgnoreVertical ) d.Y = 0; float far = d.Length();
			if ( far < least ) { least = far; nearest = n; if ( far <= 0 ) break; }
		}
		return Perimeter > 0 ? Math.Clamp( 1 - least / Perimeter, 0, 1 ) : least <= 0 ? 1 : 0;
	}

	/// <summary>Loudness for a share of the place: the sine keeps two that share it as loud as one.</summary>
	public float Amplitude( float share ) => share <= 0 ? 0 : Falloff switch
	{
		"FadeCurveType_SineAmplitude" => MathF.Sin( share * MathF.PI / 2 ),
		"FadeCurveType_LinearDecibel" => MathF.Pow( 10, (share - 1) * 60 / 20 ),   // the 60 dB it falls over are ours
		_ => share,
	};
}

/// <summary>A sound far off, now and then (a level's "big world").</summary>
public sealed class DistantSound { public AmbientSound Sound; public float MinDistance, MaxDistance, MinDelay, MaxDelay; }   // metres, seconds

/// <summary>A sound that stands somewhere and plays from the start.</summary>
public sealed class AmbienceSpot { public string Layer; public AmbientSound Sound; public Vector3 Position; }

/// <summary>
/// A level's ambience as its sound layers set it up. The areas and spots are in one layer, their shapes and places in another, and the
/// district's own partition links the two, along with the little logic that fades a district's day into its night.
/// </summary>
public sealed class Ambience
{
	public readonly List<AmbienceArea> Areas = new(); public readonly List<AmbienceSpot> Spots = new();
	/// <summary>What was left out, and why.</summary>
	public readonly List<string> Skipped = new();

	static int Id( string name ) { uint h = 5381; foreach ( var c in name ) h = (h * 33) ^ (byte)c; return (int)h; }
	static readonly int Share = Id( "RelevanceMultiplier" ), Out = Id( "Out" ), In = Id( "In" ), Day = Id( "Day" ), Night = Id( "Night" );
	const int SoundPlace = -2024647575, DistrictIn = 409172195;   // what a locator's place goes into; what the sums call the district

	static readonly int Enable = Id( "Enable" );

	// The open world's own: each district's world, and the one that says which places are rooms. Then the Kingdom and the Shard, which are
	// places by themselves and have nothing but their mission's. The other missions lie over the open city with rain and alarms: not these.
	static readonly System.Text.RegularExpressions.Regex District = new( @"^((anchor|downtown|theview|rezoning)(area\d+)?|construction|visualenvironments|kingdom|theshard)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled );

	readonly FrostbiteFileSystem fs; readonly Dictionary<Guid, EbxPartition> read = new(); readonly Dictionary<string, AmbientSound> sounds = new( StringComparer.OrdinalIgnoreCase );
	Ambience( FrostbiteFileSystem fs ) => this.fs = fs;

	/// <summary>The whole level's: its global layer and every district's.</summary>
	public static Ambience Read( FrostbiteFileSystem fs, string level )
	{
		var a = new Ambience( fs );
		a.Partition( level, Matrix4x4.Identity );
		foreach ( var (name, transform) in Levels.SubWorlds( fs, level ) ) if ( District.IsMatch( name[(name.LastIndexOf( '/' ) + 1)..] ) ) a.Partition( name, transform );
		a.read.Clear(); return a;
	}

	/// <summary>What the prefabs placed in one world's layers bring along: stations, containers, grid nodes.</summary>
	public static Ambience InPrefabs( FrostbiteFileSystem fs, string world, Matrix4x4 transform )
	{
		var a = new Ambience( fs ); var chain = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		if ( fs.ReadEbx( world ) is { } p )
			foreach ( var o in p.Objects.Where( o => o?.Type == "WorldPartReferenceObjectData" && !o.Get<bool>( "Excluded" ) ) )
				if ( a.Name( o["Blueprint"] ) is { } layer ) a.Walk( layer, Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) ) * transform, chain, false );
		a.read.Clear(); return a;
	}

	void Walk( string prefab, Matrix4x4 transform, HashSet<string> chain, bool own )
	{
		if ( chain.Count > 16 || !chain.Add( prefab ) ) return;
		try
		{
			if ( fs.ReadEbx( prefab ) is not { Root: not null } p ) return;
			if ( own ) Partition( prefab, transform, p );
			foreach ( var o in p.Root.List( "Objects" ).Select( p.Resolve ) )
				if ( o?.Type is "SpatialPrefabReferenceObjectData" or "ObjectReferenceObjectData" or "ReferenceObjectData" && !o.Get<bool>( "Excluded" ) && Name( o["Blueprint"] ) is { } target && fs.EbxRootType.GetValueOrDefault( target ) == "SpatialPrefabBlueprint" )
					Walk( target, Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) ) * transform, chain, true );
		}
		finally { chain.Remove( prefab ); }
	}

	string Name( object pointer ) => pointer is EbxPointer { Kind: EbxPointerKind.External } p && fs.EbxByGuid.TryGetValue( p.FileGuid, out var n ) ? n : null;
	AmbientSound SoundOf( object pointer )
	{
		if ( Name( pointer ) is not { } name ) return null;
		if ( !sounds.TryGetValue( name, out var s ) ) sounds[name] = s = AmbientSound.Read( fs, name );
		return s;
	}

	void Partition( string name, Matrix4x4 transform, EbxPartition own = null )
	{
		if ( (own ?? fs.ReadEbx( name )) is not { Root: not null } p ) return;
		EbxObject End( object pointer )
		{
			if ( pointer is not EbxPointer q ) return null;
			if ( q.Kind != EbxPointerKind.External ) return p.Resolve( q );
			if ( !read.TryGetValue( q.FileGuid, out var other ) ) read[q.FileGuid] = other = fs.ReadEbx( q.FileGuid );
			return other?.Objects.FirstOrDefault( o => o?.InstanceGuid == q.InstanceGuid );
		}
		List<(EbxObject From, EbxObject To, int Out, int In)> Wires( string kind ) => p.Root.List( kind ).OfType<EbxObject>().Select( c => (End( c["Source"] ), End( c["Target"] ), Convert.ToInt32( c["SourceFieldId"] ?? 0 ), Convert.ToInt32( c["TargetFieldId"] ?? 0 )) ).Where( c => c.Item1 is not null && c.Item2 is not null ).ToList();

		// everything that sounds: in a prefab it is in the prefab itself, in a world in its layers
		var parts = own is not null ? [(name, p, Matrix4x4.Identity)] : p.Objects.Where( o => o?.Type == "WorldPartReferenceObjectData" && !o.Get<bool>( "Excluded" ) && o["Blueprint"] is EbxPointer { Kind: EbxPointerKind.External } )
			.Select( o => { var g = ((EbxPointer)o["Blueprint"]).FileGuid; if ( !read.TryGetValue( g, out var e ) ) read[g] = e = fs.ReadEbx( g ); return (Name( o["Blueprint"] ) ?? "", e, Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) )); } ).Where( x => x.e is not null ).ToList();
		var things = parts.SelectMany( x => x.Item2.Objects.Where( o => o?.Type is "SoundAreaEntityData" or "SoundEntityData" ).Select( o => (Layer: x.Item1, Object: o, Local: x.Item3, Part: x.Item2) ) ).ToList();
		if ( things.Count == 0 ) return;
		var links = Wires( "LinkConnections" ); var values = Wires( "PropertyConnections" );
		// what comes on when somebody walks in somewhere is only a matter of the place: the Kingdom's great cavern
		var walked = p.Root.List( "EventConnections" ).OfType<EbxObject>().Where( c => Convert.ToInt32( (c["TargetEvent"] as EbxObject)?["Id"] ?? 0 ) == Enable && End( c["Source"] )?.Type == "PamAreaTriggerData" ).Select( c => End( c["Target"] ) ).ToHashSet();

		foreach ( var (layer, o, local, part) in things )
		{
			string called = Name( o["Sound"] ) is { } full ? full[(full.LastIndexOf( '/' ) + 1)..] : "nothing"; string where = layer[(layer.LastIndexOf( '/' ) + 1)..];
			if ( !o.Get<bool>( "EnableOnCreation", true ) && !walked.Contains( o ) ) { Skipped.Add( $"{where}: {called}: switched on by a mission" ); continue; }
			if ( o.Type == "SoundEntityData" )
			{
				if ( !o.Get<bool>( "PlayOnCreation" ) ) continue;   // something starts it: not ambience
				if ( SoundOf( o["Sound"] ) is not { Looping: true } spot ) { Skipped.Add( $"{where}: {called}: patch not simple" ); continue; }
				var place = values.FirstOrDefault( v => v.To == o && v.In == SoundPlace ).From is { } locator ? locator.Get<EbxObject>( "Transform" ) : o.Get<EbxObject>( "Transform" );
				Spots.Add( new() { Layer = where, Sound = spot, Position = (Transforms.LinearTransform( place ) * local * transform).Translation } );
				continue;
			}
			if ( Rule( values, o, part ) is not { } rule ) { Skipped.Add( $"{where}: {called}: driven by something not read yet" ); continue; }
			// some have no sound of their own
			int kind = Convert.ToInt32( o["AreaType"] ); var far = Name( o["BigWorld"] ); bool none = Name( o["Sound"] ) is null; if ( none && kind == 0 && far is null ) continue;
			AmbientSound sound = null; if ( !none && (sound = SoundOf( o["Sound"] )) is not { Looping: true } ) { Skipped.Add( $"{where}: {called}: patch not simple" ); continue; }
			var area = new AmbienceArea { Layer = where, Sound = sound, Priority = Convert.ToInt32( o["Priority"] ), Floor = o.Get<float>( "MinRelevanceBudget" ), Kind = kind, Perimeter = o.Get<float>( "PerimeterSize" ), Falloff = o["RelevanceFalloff"]?.ToString(), IgnoreVertical = o.Get<bool>( "IgnoreVerticalPerimeter" ), Rule = rule };
			var ends = links.Where( l => l.From == o ).Select( l => l.To ).Concat( links.Where( l => l.To == o ).Select( l => l.From ) ).ToList();
			area.Shapes.AddRange( ends.Select( e => AmbienceShape.From( e, transform ) ).Where( s => s is not null ) );
			if ( area.Shapes.Count == 0 && rule.District is null && rule.Hours is null && rule.Room == RoomPart.None ) { Skipped.Add( $"{where}: {called}: no place" ); continue; }
			if ( far is not null ) area.Distant = Distant( far );
			Areas.Add( area );
		}
	}

	List<DistantSound> Distant( string settings )
	{
		var result = new List<DistantSound>(); if ( fs.ReadEbx( settings ) is not { } p ) return result;
		foreach ( var s in p.Root.List( "Settings" ).Select( p.Resolve ).Where( s => s is not null ) )
			if ( SoundOf( s["Sound"] ) is { Looping: false } sound ) result.Add( new() { Sound = sound, MinDistance = Convert.ToSingle( s["MinDistance"] ?? 0 ), MaxDistance = Convert.ToSingle( s["MaxDistance"] ?? 0 ), MinDelay = s.Get<float>( "MinDelayTimeInMinutes" ) * 60, MaxDelay = s.Get<float>( "MaxDelayTimeInMinutes" ) * 60 } );
			else Skipped.Add( $"distant {Name( s["Sound"] )?.Split( '/' )[^1]}: patch not simple" );
		return result;
	}

	/// <summary>
	/// What feeds an area's share, followed back through the level's logic. Nothing does for most. For the districts it is always the
	/// same: the time of day's Day or Night, if this is the district, gliding over five seconds. Null: something else.
	/// </summary>
	static AmbienceRule Rule( List<(EbxObject From, EbxObject To, int Out, int In)> values, EbxObject area, EbxPartition layer )
	{
		var rule = new AmbienceRule(); var feed = values.FirstOrDefault( v => v.To == area && v.In == Share );
		if ( feed.From is null ) return rule;
		if ( feed.From.Type == "FloatInterpolatorEntityData" ) { rule.Glide = feed.From.Get<float>( "Duration" ); var last = feed.From; feed = values.FirstOrDefault( v => v.To == last && v.In == In ); }
		// the room mixer's outputs
		static RoomPart Part( int output ) => output switch { -356543863 => RoomPart.Small, -170583366 => RoomPart.Large, -119896919 => RoomPart.Hall, 834315094 => RoomPart.Vent, 1965180603 => RoomPart.Inside, _ => RoomPart.None };
		if ( feed.From?.Type == "MixerEntityData" ) { rule.Room = Part( feed.Out ); return rule.Room == RoomPart.None ? null : rule; }
		if ( feed.From?.Type == "MathEntityData" )
		{
			// The View's flats take the small room and the large one together. Its layer is only there in The View, which the rest has to be told.
			var parts = values.Where( v => v.To == feed.From && v.From.Type == "MixerEntityData" ).Select( v => Part( v.Out ) ).ToList();
			if ( parts.Count == 2 && parts.Contains( RoomPart.Small ) && parts.Contains( RoomPart.Large ) ) { rule.Room = RoomPart.SmallOrLarge; rule.District = 2; return rule; }
			// if ( district == k ) then that hour's share, else 0
			var code = (feed.From["Assembly"] as EbxObject)?.List( "Instructions" ).OfType<EbxObject>().Select( i => (Op: i["Code"]?.ToString()["MathOpCode_".Length..], Value: Convert.ToInt32( i["Param1"] )) ).ToList();
			if ( code is null || !code.Select( c => c.Op ).SequenceEqual( ["InputI", "ConstI", "EqI", "InputF", "ConstF", "Func", "Return"] ) || code[0].Value != DistrictIn || code[4].Value != 0 ) return null;
			rule.District = code[1].Value; var sum = feed.From; int wanted = code[3].Value; feed = values.FirstOrDefault( v => v.To == sum && v.In == wanted );
		}
		if ( feed.From?.Type == "TimeOfDaySwitchEntityData" ) { rule.Hours = (Convert.ToSingle( feed.From["On"] ), Convert.ToSingle( feed.From["Off"] ), Convert.ToSingle( feed.From["FadeInDuration"] ), Convert.ToSingle( feed.From["FadeOutDuration"] )); return rule; }
		if ( feed.From?.Type != "TimeOfDayBlendEntityData" || feed.Out != Day && feed.Out != Night ) return null;
		// the blend's intervals stand beside it in the area's layer: each lasts until the next
		var hours = feed.From.List( "TimeOfDayIntervals" ).Select( layer.Resolve ).Where( i => i?["Name"] is not null ).OrderBy( i => Convert.ToSingle( i["ActivateTime"] ) ).ToList(); int at = hours.FindIndex( i => Id( i["Name"].ToString() ) == feed.Out );
		if ( at < 0 ) return null;
		var (mine, next) = (hours[at], hours[(at + 1) % hours.Count]);
		rule.Hours = (Convert.ToSingle( mine["ActivateTime"] ), Convert.ToSingle( next["ActivateTime"] ), Convert.ToSingle( mine["BlendTime"] ), Convert.ToSingle( next["BlendTime"] ));
		return rule;
	}
}

/// <summary>The city's map: which of its areas a place belongs to (0 Anchor, 1 Downtown, 2 The View, 3 Rezoning, 4 the train station, 5 the Shard).</summary>
public sealed class DistrictMap
{
	readonly List<(int Area, int Index, bool Underground, AmbienceShape Shape)> parts = new(); int fallback, fallbackIndex; float boundary;
	public int Parts => parts.Count;
	/// <summary>The numbers its districts have: finer than the areas, Downtown alone is four.</summary>
	public IEnumerable<int> Districts => parts.Select( p => p.Index ).Append( fallbackIndex ).Distinct();

	public static DistrictMap Read( FrostbiteFileSystem fs, string level )
	{
		var map = new DistrictMap(); string folder = level[..(level.LastIndexOf( '/' ) + 1)]; if ( folder.EndsWith( "/sp_maincity/sp_maincity/" ) ) folder = folder[..^12];
		var read = new Dictionary<Guid, EbxPartition>();
		(EbxObject O, EbxPartition In) End( EbxPartition p, object pointer )
		{
			if ( pointer is not EbxPointer q ) return default;
			if ( q.Kind != EbxPointerKind.External ) return (p.Resolve( q ), p);
			if ( !read.TryGetValue( q.FileGuid, out var other ) ) read[q.FileGuid] = other = fs.ReadEbx( q.FileGuid );
			return (other?.Objects.FirstOrDefault( o => o?.InstanceGuid == q.InstanceGuid ), other);
		}
		int AreaOf( EbxPartition p, object district ) => End( p, district ).O is { } d ? Convert.ToInt32( d["DistrictAreaIndex"] ) : 0;
		int IndexOf( EbxPartition p, object district ) => End( p, district ).O is { } d ? Convert.ToInt32( d["DistrictIndex"] ) : 0;
		foreach ( var name in fs.EbxRootType.Where( x => x.Value is "SubWorldData" or "LevelData" && x.Key.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) && x.Key.EndsWith( "/mainlogic", StringComparison.OrdinalIgnoreCase ) ).Select( x => x.Key ) )
		{
			if ( fs.ReadEbx( name ) is not { } p ) continue;
			var links = p.Root.List( "LinkConnections" ).OfType<EbxObject>().Select( c => (From: End( p, c["Source"] ), To: End( p, c["Target"] )) ).ToList();
			foreach ( var (from, to) in links.Where( l => l.From.O?.Type == "PamMapDistrictEntityData" && l.To.O?.Type == "PamMapDistrictPartEntityData" ) )
				foreach ( var shape in links.Where( l => l.From.O == to.O && l.To.O?.Type == "VolumeVectorShapeData" ) )
					if ( AmbienceShape.From( shape.To.O, Matrix4x4.Identity ) is { } s ) map.parts.Add( (AreaOf( from.In, from.O["District"] ), IndexOf( from.In, from.O["District"] ), to.O.Get<bool>( "Underground" ), s) );
			foreach ( var part in p.Objects.Where( o => o?.Type == "WorldPartReferenceObjectData" ).Select( o => o["Blueprint"] ).OfType<EbxPointer>() )
				if ( fs.EbxByGuid.TryGetValue( part.FileGuid, out var layer ) && layer.Contains( "areasandbuildings", StringComparison.OrdinalIgnoreCase ) && fs.ReadEbx( layer ) is { } l && l.Objects.FirstOrDefault( o => o?.Type == "PamMapDistrictManagerEntityData" ) is { } manager )
					(map.fallback, map.fallbackIndex, map.boundary) = (AreaOf( l, manager["FallbackDistrict"] ), IndexOf( l, manager["FallbackDistrict"] ), manager.Get<float>( "DistrictBoundaryWidth" ));
		}
		return map.parts.Count > 0 ? map : null;
	}

	/// <summary>The area number at a place; a part that lies underground only counts between its own floor and ceiling.</summary>
	public int At( Vector3 p )
	{
		foreach ( var x in parts ) if ( x.Underground && x.Shape.Inside( p.X, p.Z ) && p.Y >= x.Shape.Outline[0].Y && p.Y <= x.Shape.Outline[0].Y + x.Shape.Height ) return x.Area;
		foreach ( var x in parts ) if ( !x.Underground && x.Shape.Inside( p.X, p.Z ) ) return x.Area;
		return fallback;
	}

	/// <summary>
	/// The district's own number at a place. Between districts the nearest counts as long as it is within DistrictBoundaryWidth, 100
	/// metres; that this is what the number is for is a guess.
	/// </summary>
	public int DistrictAt( Vector3 p )
	{
		foreach ( var x in parts ) if ( x.Underground && x.Shape.Inside( p.X, p.Z ) && p.Y >= x.Shape.Outline[0].Y && p.Y <= x.Shape.Outline[0].Y + x.Shape.Height ) return x.Index;
		int best = fallbackIndex; float least = boundary;
		foreach ( var x in parts )
		{
			if ( x.Underground ) continue; if ( x.Shape.Inside( p.X, p.Z ) ) return x.Index;
			var d = x.Shape.Nearest( p ) - p; d.Y = 0; if ( d.Length() < least ) { least = d.Length(); best = x.Index; }
		}
		return best;
	}

	public string Describe() => $"fallback {fallback}; " + string.Join( "; ", parts.Select( p => $"{p.Area}{(p.Underground ? " underground" : "")} {p.Shape.Outline.Length} points at {p.Shape.Outline[0].Y:0} + {p.Shape.Height:0}" ) );
}
