using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// An AntState resource: the data of EA's animation system, ANT. It describes itself. One "GD.REFL" chunk lists every type with
/// its fields, names and offsets, then one "GD.DATA" chunk follows per object; everything is big-endian, and arrays and strings
/// are a count and a position counted from the object. Worked out from the game's files (2026-12-16).
/// </summary>
public sealed class AntPackage
{
	sealed class Field { public string Name; public int Offset; public bool Array; public Type Of; }
	sealed class Type { public string Name; public int Size, Align; public readonly Dictionary<string, Field> Fields = new(); }

	const int Header = 32;                                  // before an object's own fields (most records; see Fields)
	/// <summary>Where a record's own fields start: its header's big-endian 16 bits at +28. 32 for every object, but 40 for 74 base parts in the
	/// city package (2026-12-21: the CollisionDriverAsset bases of the walking / falling / dash drivers, the SplineDriverAsset bases of the
	/// pipe / ladder / bar drivers, VolumeProperty, CollisionVolumeAsset, LedgeAlignDriverAsset): a constant 32 read those 8 bytes early.</summary>
	int Fields( int record ) => U16( record + 28 ) is var h && h >= Header && h <= 64 ? h : Header;
	readonly byte[] d;
	readonly Dictionary<uint, Type> types = new();          // by the hash objects carry
	readonly Dictionary<Guid, int> objects = new();         // where each object starts
	readonly Dictionary<(string Type, string Name), int> named = new();
	readonly HashSet<(string Type, string Name)> twice = new();   // names two objects of a type share: Loco_Land is a Protector's take and a gunman's
	readonly Dictionary<Guid, uint> exports = new();        // what the game's other files call some of them

	public AntPackage( byte[] data )
	{
		d = data;
		int at = d.AsSpan().IndexOf( "GD.REFLb"u8 );
		if ( at < 0 ) return;                               // some levels have an empty one
		ReadTypes( at + 16 );
		// the ones that can be asked for from outside: sixteen bytes of id, then the first four of the id the object has in here
		int until = d.AsSpan().IndexOf( "GD.STRM"u8 );
		for ( int e = 0x3C; e + 20 <= until; e += 20 ) exports[Id( e )] = BitConverter.ToUInt32( d, e + 16 );
		// a chunk: eight letters, its size with all of that, the size in use, the content
		for ( at += (int)U32( at + 8 ); at + 16 < d.Length && d.AsSpan( at, 7 ).SequenceEqual( "GD.DATA"u8 ); at += (int)U32( at + 8 ) )
		{
			int o = at + 16;
			if ( !types.TryGetValue( U32( o + 20 ), out var type ) ) continue;
			if ( type.Fields.TryGetValue( "__guid", out var g ) ) objects[Id( o + Fields( o ) + g.Offset )] = o;
			if ( type.Fields.TryGetValue( "__name", out var n ) && String( o, o + Fields( o ) + n.Offset ) is { Length: > 0 } name ) { if ( !named.TryAdd( (type.Name, name), o ) ) twice.Add( (type.Name, name) ); }
		}
	}

	uint U32( int at ) => (uint)(d[at] << 24 | d[at + 1] << 16 | d[at + 2] << 8 | d[at + 3]);
	int U16( int at ) => d[at] << 8 | d[at + 1];
	int Position( int at ) => (int)U32( at + 4 );           // 64 bits, and no package is that long
	Guid Id( int at ) => new( d.AsSpan( at, 16 ) );
	string Text( int at ) { int end = at; while ( d[end] != 0 ) end++; return Encoding.ASCII.GetString( d, at, end - at ); }
	string String( int o, int field ) => U32( field ) == 0 ? "" : Text( o + Position( field + 8 ) );

	void ReadTypes( int table )
	{
		int count = Position( table ); var at = new Dictionary<int, Type>();
		for ( int i = 0; i < count; i++ ) at[Position( table + 8 + i * 8 )] = new Type();
		foreach ( var (offset, type) in at )
		{
			// first field (counting down from 0 for the ones every object has), last field, size, alignment, names, ..., hash
			int t = table + offset, names = t + (int)U32( t + 16 ), first = (int)U32( t ), last = (int)U32( t + 4 );
			type.Size = (int)U32( t + 8 ); type.Align = Math.Max( 1, (int)U32( t + 12 ) ); type.Name = Text( names + 1 );
			for ( int f = first, e = t + Header; last >= 0 && f <= last; f++, e += 32 )
			{
				var field = new Field { Name = Text( names + (int)U32( e + 12 ) ), Offset = (int)U32( e + 8 ), Array = U16( e + 18 ) != 0, Of = at.GetValueOrDefault( Position( e + 24 ) ) };
				type.Fields[field.Name] = field;
			}
			if ( U32( t + 28 ) is > 0xFFFF and var hash ) types[hash] = type;
		}
	}

	/// <summary>One object, or the part of it that belongs to its base type.</summary>
	public readonly struct Item
	{
		readonly AntPackage p; readonly Type type; readonly int o, at;
		internal Item( AntPackage package, object ofType, int start, int fields ) { p = package; type = (Type)ofType; o = start; at = fields; }
		public bool Valid => p is not null;
		public string TypeName => type.Name;
		Field F( string name ) => type.Fields.GetValueOrDefault( name );

		public int Int( string name )
		{
			if ( F( name ) is not { } f ) return 0;
			int a = at + f.Offset;
			return f.Of.Name switch { "UInt8" or "Bool" => p.d[a], "Int8" => (sbyte)p.d[a], "UInt16" => p.U16( a ), "Int16" => (short)p.U16( a ), _ => (int)p.U32( a ) };
		}
		public float Float( string name ) => F( name ) is { } f ? BitConverter.UInt32BitsToSingle( p.U32( at + f.Offset ) ) : 0;
		/// <summary>A number field whatever its type: a Float32 as it is, the integer types by <see cref="Int"/>.</summary>
		public float Number( string name ) => F( name ) is { } f ? f.Of.Name is "Float32" or "Float" ? Float( name ) : Int( name ) : 0;
		public Guid Guid( string name ) => F( name ) is { } f ? p.Id( at + f.Offset ) : default;
		/// <summary>A field that has fields of its own, such as a vector.</summary>
		public Item Struct( string name ) => F( name ) is { } f ? new( p, f.Of, o, at + f.Offset ) : default;
		public string String( string name ) => F( name ) is { } f ? p.String( o, at + f.Offset ) : "";

		(int First, int Count) List( string name ) => F( name ) is { Array: true } f ? (o + p.Position( at + f.Offset + 8 ), (int)p.U32( at + f.Offset )) : (0, 0);
		public int[] Ints( string name )
		{
			var (first, count) = List( name ); var all = new int[count]; if ( count == 0 ) return all;
			string of = F( name ).Of.Name; int size = F( name ).Of.Size;
			for ( int i = 0; i < count; i++ ) { int a = first + i * size; all[i] = of switch { "UInt8" => p.d[a], "UInt16" => p.U16( a ), "Int16" => (short)p.U16( a ), _ => (int)p.U32( a ) }; }
			return all;
		}
		public float[] Floats( string name ) { var (first, count) = List( name ); var all = new float[count]; for ( int i = 0; i < count; i++ ) all[i] = BitConverter.UInt32BitsToSingle( p.U32( first + i * 4 ) ); return all; }
		public byte[] Bytes( string name ) { var (first, count) = List( name ); return p.d.AsSpan( first, count ).ToArray(); }
		public Guid[] Guids( string name ) { var (first, count) = List( name ); var all = new Guid[count]; for ( int i = 0; i < count; i++ ) all[i] = p.Id( first + i * 16 ); return all; }
		public Item[] Items( string name )
		{
			var (first, count) = List( name ); var all = new Item[count]; if ( count == 0 ) return all;
			var of = F( name ).Of; int step = (of.Size + of.Align - 1) / of.Align * of.Align;
			for ( int i = 0; i < count; i++ ) all[i] = new( p, of, o, first + i * step );
			return all;
		}
		/// <summary>The objects a list points at. They lie inside this one, and everything in there counts from where the outermost begins.</summary>
		public Item[] Inside( string name )
		{
			var (first, count) = List( name ); var all = new List<Item>( count );
			for ( int i = 0; i < count; i++ ) if ( p.Position( first + i * 8 ) is > 0 and var up && p.types.TryGetValue( p.U32( o + up + 20 ), out var of ) ) all.Add( new( p, of, o, o + up + p.Fields( o + up ) ) );
			return all.ToArray();
		}
		/// <summary>What the object has from the type it derives from.</summary>
		public Item Base => Ref( "__base" );
		/// <summary>The one object a field points at (it lies inside this one): an actor's TrajectoryState.</summary>
		public Item Ref( string name ) => F( name ) is { } f && p.Position( at + f.Offset ) is > 0 and var up && p.types.TryGetValue( p.U32( o + up + 20 ), out var of ) ? new( p, of, o, o + up + p.Fields( o + up ) ) : default;
	}

	Item Open( int o ) => types.TryGetValue( U32( o + 20 ), out var type ) ? new( this, type, o, o + Fields( o ) ) : default;
	/// <summary>
	/// The package looked in for what this one lacks. A sub-level's package holds its own clips (Noah's habitat clips are in the lair's)
	/// while their controllers, rigs and the rest can be in the city's.
	/// </summary>
	public AntPackage Next;
	Item Own( Guid id ) => objects.TryGetValue( id, out int o ) ? Open( o ) : default;
	/// <summary>
	/// What a rig takes for the channels a clip leaves out: RigAsset DefaultVector4Values (rotations) and DefaultVector3Values (translations), by
	/// bone. They are not the skeleton's bind pose: Faith's AITrajectory lies a quarter turn to the right and her CameraBase a quarter turn to the
	/// left of it, so a clip without those two channels (HangFreeEnd, HangClimb128Up) had her camera look 90 degrees to her right (2026-12-24).
	/// </summary>
	public (Dictionary<string, Quaternion> Turns, Dictionary<string, Vector3> Moves) RigDefaults( string rig )
	{
		lock ( rigDefaults )
		{
			if ( rigDefaults.TryGetValue( rig, out var made ) ) return made;
			made = (new(), new()); var r = Find( "RigAsset", rig );
			if ( r.Valid && AntClip.Slots( this, rig ) is { } slots )
			{
				foreach ( var d in r.Items( "DefaultVector4Values" ) )
					if ( slots.GetValueOrDefault( d.Int( "DofId" ) ) is { } n && n.EndsWith( ".q" ) && d.Struct( "Value" ) is var v ) made.Turns[n[..^2]] = Quaternion.Normalize( new( v.Float( "x" ), v.Float( "y" ), v.Float( "z" ), v.Float( "w" ) ) );
				foreach ( var d in r.Items( "DefaultVector3Values" ) )
					if ( slots.GetValueOrDefault( d.Int( "DofId" ) ) is { } n && n.EndsWith( ".t" ) && d.Struct( "Value" ) is var v ) made.Moves[n[..^2]] = new( v.Float( "x" ), v.Float( "y" ), v.Float( "z" ) );
			}
			return rigDefaults[rig] = made;
		}
	}
	readonly Dictionary<string, (Dictionary<string, Quaternion> Turns, Dictionary<string, Vector3> Moves)> rigDefaults = new();

	public Item Find( Guid id ) => objects.TryGetValue( id, out int o ) ? Open( o ) : Next is null ? default : Next.Find( id );
	/// <summary>By name; or, for a name two share, by the one it is made of the name and the id: Loco_Land@1c530800.</summary>
	public Item Find( string type, string name ) => name.LastIndexOf( '@' ) is > 0 and var k && Guid.TryParseExact( name[(k + 1)..].PadRight( 32, '0' ), "N", out var id ) ? Find( id ) : named.TryGetValue( (type, name), out int o ) ? Open( o ) : Next is null ? default : Next.Find( type, name );
	/// <summary>Whether more than one object of a type has that name.</summary>
	public bool Twice( string type, string name ) => twice.Contains( (type, name) );
	/// <summary>What a name that two share is called here: with the id of the one meant.</summary>
	public static string Exact( string name, Guid id ) => name + "@" + id.ToString( "N" )[..8];
	/// <summary>What an AntRef in one of the game's other files points at.</summary>
	public Item Export( Guid asset ) => exports.TryGetValue( asset, out uint id ) ? Own( new Guid( [(byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0] ) ) : Next is null ? default : Next.Export( asset );
	/// <summary>What of a type the game's other files can point at, and by which id.</summary>
	public IEnumerable<(Guid Asset, string Name)> Exported( string type, string prefix ) => exports.Keys.Select( g => (g, Export( g )) ).Where( e => e.Item2.Valid && e.Item2.TypeName == type ).Select( e => (e.g, e.Item2.String( "__name" )) ).Where( e => e.Item2.StartsWith( prefix ) );
	public IEnumerable<string> Names( string type ) => named.Keys.Where( k => k.Type == type ).Select( k => k.Name );
}

/// <summary>A clip of ANT's, as bones by name: for every frame a rotation, and for some a translation, relative to the parent.</summary>
public sealed class AntClip
{
	public string Name;
	public int Frames;
	public float FrameRate;
	/// <summary>How fast the character moves along in it, metres a second.</summary>
	public float Speed;
	public readonly Dictionary<string, Quaternion[]> Rotations = new();      // one value where it never changes
	public readonly Dictionary<string, Vector3[]> Translations = new();
	/// <summary>Single numbers by name: the muscles of a face, from LBrowInUp_01 to RLidSqueeze_97, mostly from 0 to 1 (see FacePoses).</summary>
	public readonly Dictionary<string, float[]> Numbers = new();
	/// <summary>What its rig takes for the channels it leaves out (<see cref="AntPackage.RigDefaults"/>).</summary>
	public (Dictionary<string, Quaternion> Turns, Dictionary<string, Vector3> Moves) Defaults = (new(), new());

	/// <summary>
	/// Read a clip for a rig. The clip names an animation; its channels name degrees of freedom by number; the rig knows which
	/// bone each number is: "LeftArm.q" the rotation, "Hips.t" the translation.
	/// </summary>
	public static AntClip Read( AntPackage p, string name, string rig ) => Read( p, p.Find( "ClipControllerAsset", name ), rig );
	public static AntClip Read( AntPackage p, AntPackage.Item controller, string rig )
	{
		if ( controller.Valid && controller.TypeName == "LoopingControllerAsset" ) controller = p.Find( controller.Guid( "SubjectControllerAsset" ) );
		if ( !controller.Valid || p.Find( controller.Guids( "Anims" ).FirstOrDefault() ) is not { Valid: true } animation ) return null;
		var channels = p.Find( animation.Base.Guid( "ChannelToDofAsset" ) ).Ints( "DofIds" );
		var slots = Slots( p, rig ); if ( slots is null ) return null;
		var names = channels.Select( c => slots.GetValueOrDefault( c ) ).ToArray();
		var clip = new AntClip { Name = controller.String( "__name" ), FrameRate = controller.Float( "FPS" ), Defaults = p.RigDefaults( rig ) };   // TimeScale turns its ticks into frames, it does not slow the clip down
		bool read = animation.TypeName switch { "RawAnimationAsset" => clip.ReadRaw( animation, names ), "DctAnimationAsset" => clip.ReadDct( animation, names ), "VbrAnimationAsset" => clip.ReadVbr( animation, names ), "CurveAnimationAsset" => clip.ReadCurve( animation, names ), _ => false };
		if ( !read || clip.Frames < 2 ) return null;
		// TrimOffset (the AnimationAsset base's): the stored keys begin that many frames into the clip, the leading frames cut off as the first
		// key. Read from the data, 2026-12-20: the sequences' pieces end exactly on the last stored key once it is counted (MeleeMissMoveEnemy,
		// trim -20, 45 keys: MeleeMissMoveEnemyMissSeq ends at frame 64 = key 44; MeleeMissMoveEnemy2, trim -6: its Miss2Seq ends at frame 28 = key
		// 22; MeleeMiss, trim -3: MeleeMiss1Seq begins at frame 3 = key 0). Without it those clips played early and ran off their ends.
		int lead = (int)MathF.Round( -animation.Base.Float( "TrimOffset" ) ); // a float in the type
		if ( lead > 0 && lead < 10000 ) clip.Lead( lead );
		// Modes, bit 16: played backwards. Six clips of the city's package have it (JumpFastLoopReversed's animation is JumpFastLoop's to the last
		// number, DoorCloseInwards' is DoorOpenInwards'; Loco_WalkStillBwd, HangIdleFreeRight, BatonIdle; read 2026-12-25)
		if ( (controller.Int( "Modes" ) & 16) != 0 )
		{
			foreach ( var all in clip.Rotations.Values ) Array.Reverse( all ); foreach ( var all in clip.Translations.Values ) Array.Reverse( all ); foreach ( var all in clip.Numbers.Values ) Array.Reverse( all );
		}
		if ( clip.FrameRate <= 0 ) clip.FrameRate = 30;
		if ( clip.Translations.TryGetValue( "AITrajectory", out var way ) && way.Length > 1 ) clip.Speed = Vector3.Distance( way[0], way[^1] ) / ((clip.Frames - 1) / clip.FrameRate);
		return clip;
	}

	/// <summary>The clip with <paramref name="lead"/> frames before its first key, each that key (every per-frame channel; constant ones stay one value).</summary>
	void Lead( int lead )
	{
		T[] Pad<T>( T[] all ) { if ( all.Length != Frames ) return all; var made = new T[Frames + lead]; for ( int i = 0; i < lead; i++ ) made[i] = all[0]; Array.Copy( all, 0, made, lead, all.Length ); return made; }
		foreach ( var k in Rotations.Keys.ToList() ) Rotations[k] = Pad( Rotations[k] );
		foreach ( var k in Translations.Keys.ToList() ) Translations[k] = Pad( Translations[k] );
		foreach ( var k in Numbers.Keys.ToList() ) Numbers[k] = Pad( Numbers[k] );
		Frames += lead;
	}

	/// <summary>A rig's degrees of freedom by number.</summary>
	internal static Dictionary<int, string> Slots( AntPackage p, string rig )
	{
		var r = p.Find( "RigAsset", rig ); if ( !r.Valid ) return null;
		var ids = r.Ints( "DofIds" ); var first = r.Ints( "DofSetIdIndices" ); var sets = r.Guids( "RigDofSets" ); var all = new Dictionary<int, string>();
		for ( int s = 0; s < sets.Length && s < first.Length; s++ )
		{
			if ( p.Find( sets[s] ) is not { Valid: true } layout ) continue;
			var slots = layout.Items( "Slots" );
			for ( int i = 0; i < slots.Length && first[s] + i < ids.Length; i++ ) all.TryAdd( ids[first[s] + i], slots[i].String( "Name" ) );
		}
		return all;
	}

	void Number( string channel, int[] keys, Func<int, float> at )
	{
		if ( channel is null || channel.EndsWith( ".s" ) ) return; var all = Numbers[channel] = new float[keys is null ? 1 : Frames]; if ( keys is null ) { all[0] = at( 0 ); return; }
		for ( int k = 0, t = 0; t < Frames; t++ )
		{
			while ( k < keys.Length - 1 && keys[k + 1] <= t ) k++;
			all[t] = keys[k] >= t || k == keys.Length - 1 ? at( k ) : at( k ) + (at( k + 1 ) - at( k )) * (t - keys[k]) / (keys[k + 1] - keys[k]);
		}
	}

	void Put( string channel, int frame, int frames, ReadOnlySpan<float> v )
	{
		if ( channel is null ) return;
		if ( channel.EndsWith( ".q" ) )
		{
			if ( !Rotations.TryGetValue( channel[..^2], out var all ) ) Rotations[channel[..^2]] = all = new Quaternion[frames];
			all[frame] = Quaternion.Normalize( new( v[0], v[1], v[2], v[3] ) );
		}
		else if ( channel.EndsWith( ".t" ) )
		{
			if ( !Translations.TryGetValue( channel[..^2], out var all ) ) Translations[channel[..^2]] = all = new Vector3[frames];
			all[frame] = new( v[0], v[1], v[2] );
		}
	}

	/// <summary>One channel's keys, four numbers each and `step` apart, as a value for every frame.</summary>
	void Spread( string channel, int[] keys, float[] data, int first, int step, bool rotation )
	{
		if ( channel is null ) return;
		Span<float> mid = stackalloc float[4];
		for ( int k = 0, t = 0; t < Frames; t++ )
		{
			while ( k < keys.Length - 1 && keys[k + 1] <= t ) k++;
			var from = data.AsSpan( k * step + first, 4 );
			if ( keys[k] >= t || k == keys.Length - 1 ) { Put( channel, t, Frames, from ); continue; }
			var to = data.AsSpan( (k + 1) * step + first, 4 ); float share = (t - keys[k]) / (float)(keys[k + 1] - keys[k]);
			float sign = rotation && from[0] * to[0] + from[1] * to[1] + from[2] * to[2] + from[3] * to[3] < 0 ? -1 : 1;   // the short way round
			for ( int i = 0; i < 4; i++ ) mid[i] = from[i] + (to[i] * sign - from[i]) * share;
			Put( channel, t, Frames, mid );
		}
	}

	/// <summary>
	/// Compressed keys, with the transform pictures are compressed with: every eight keys of a channel are eight waves, from
	/// none to fast, and the fast ones of a slow channel are left out or kept in few bits. The channels are in the clip's own order,
	/// rotations, then translations, then single numbers in fours. A channel's description says how many of its waves are there;
	/// BitsPerSubblock how many bits x, y, z and w of each take (15 = CatchAllBitCount); the bits run on without a gap.
	/// The first wave, the mean, counts from DeltaBase, and the first block leaves it out because there it is DeltaBase.
	/// </summary>
	bool ReadDct( AntPackage.Item a, string[] names )
	{
		var keys = a.Ints( "KeyTimes" ); var waves = a.Bytes( "DofTableDescBytes" ); var bits = a.Ints( "BitsPerSubblock" ); var data = a.Bytes( "Data" );
		int[][] mean = [a.Ints( "DeltaBaseX" ), a.Ints( "DeltaBaseY" ), a.Ints( "DeltaBaseZ" ), a.Ints( "DeltaBaseW" )];
		int channels = waves.Length, quats = a.Int( "NumQuats" ), vectors = a.Int( "NumVec3" ), most = a.Int( "CatchAllBitCount" ); float scale = a.Int( "QuantizeMultBlock" );
		if ( keys.Length == 0 || scale <= 0 || quats + vectors > channels || mean.Any( m => m.Length < channels ) || waves.Sum( w => w >> 4 ) > bits.Length ) return false;
		Frames = keys[^1] + 1;
		int step = channels * 4, blocks = (keys.Length + 7) / 8, at = 0, end = data.Length * 8;
		var all = new float[blocks * 8 * step]; Span<float> wave = stackalloc float[32];
		for ( int b = 0; b < blocks; b++ )
			for ( int c = 0, sub = 0; c < channels; c++ )
			{
				int count = waves[c] >> 4; wave.Clear();
				for ( int w = 0; w < count; w++, sub++ )
				{
					if ( b == 0 && w == 0 ) continue;
					for ( int i = 0; i < 4; i++ )
					{
						int n = bits[sub] >> (12 - i * 4) & 15; if ( n == 15 ) n = most;
						if ( n == 0 ) continue;
						if ( at + n > end ) return false;
						int value = 0; for ( int k = 0; k < n; k++, at++ ) value = value << 1 | data[at >> 3] >> (7 - (at & 7)) & 1;
						wave[w * 4 + i] = value << (32 - n) >> (32 - n);        // the top bit is the sign
					}
				}
				for ( int i = 0; i < 4; i++ )
				{
					// 16 bits, as the game counts: DoorBarge's way ran from 1.37 m to -5.01 where the sum left them (4 of the city's 182 such clips, 2026-12-25)
					wave[i] = (short)((int)wave[i] + mean[i][c]);
					for ( int k = 0; k < 8; k++ )
					{
						float sum = wave[i] * 0.25f; for ( int w = 1; w < count; w++ ) sum += wave[w * 4 + i] * Cosines[k * 8 + w];
						all[(b * 8 + k) * step + c * 4 + i] = sum / scale;
					}
				}
			}
		for ( int n = 0; quats + vectors + n < names.Length; n++ )
		{
			int c = quats + vectors + n / 4, at4 = c * 4 + n % 4; if ( c >= channels ) break;
			Number( names[quats + vectors + n], waves[c] >> 4 == 0 ? null : keys, k => all[k * step + at4] );
		}
		for ( int c = 0; c < quats + vectors && c < names.Length; c++ )
			if ( waves[c] >> 4 == 0 ) Put( names[c], 0, 1, all.AsSpan( c * 4, 4 ) ); else Spread( names[c], keys, all, c * 4, step, c < quats );
		return true;
	}
	static readonly float[] Cosines = Enumerable.Range( 0, 64 ).Select( i => 0.5f * MathF.Cos( (2 * (i / 8) + 1) * (i % 8) * MathF.PI / 16 ) ).ToArray();

	/// <summary>
	/// The same waves packed tighter, each block at a quality of its own. Data holds, one after another: which frames have keys (so many
	/// with, so many without, ...), the still channels as indices into ConstantPalette, which channels move (again in turns, moving
	/// first), for every moving number the widths of its eight waves in four bits each, and the blocks of eight keys.
	/// A block has three bytes of quality, for rotations, the trajectory and the rest, and then bits, read from its END backwards, lowest bit
	/// first. For each number: one bit for every wave that has a width, whether it is there; the signs of those that are (1 is plus); their
	/// sizes. What a wave's one is worth was measured, not found written anywhere: from rotations, whose length must come out as 1.
	/// Worked out 2026-12-17; all 659 blocks of the city's package end on their last byte.
	/// </summary>
	bool ReadVbr( AntPackage.Item a, string[] names )
	{
		int Count( string field ) => a.Int( field ) & 0xFFFF;
		var d = a.Bytes( "Data" ); var sizes = a.Ints( "FrameBlockSizes" ); var palette = a.Floats( "ConstantPalette" );
		int q = Count( "QuaternionCount" ), v = Count( "Vector3Count" ), f = Count( "FloatCount" ), cq = Count( "ConstQuaternionCount" ), cv = Count( "ConstVector3Count" ), cf = Count( "ConstFloatCount" );
		int count = Count( "NumKeys" ), runs = Count( "KeyTimeSize" ), map = runs + cq * 4 + cv * 3 + cf, widths = map + Count( "ConstChanMapSize" ), numbers = q * 4 + v * 3 + f;
		if ( count == 0 || q + v + f + cq + cv + cf != names.Length || sizes.Length != (count + 7) / 8 && numbers > 0 || widths + numbers * 4 + sizes.Sum() > d.Length ) return false;

		var keys = new int[count];
		if ( runs == 0 ) for ( int i = 0; i < count; i++ ) keys[i] = i;
		else for ( int i = 0, k = 0, t = 0; i < runs; t += d[i], i++ ) if ( i % 2 == 0 ) for ( int n = 0; n < d[i] && k < count; n++ ) keys[k++] = t + n;
		Frames = keys[^1] + 1;

		// all numbers are kept as shares of what the clip needs, of the rotations, the trajectory and the translations each
		(float, float) Range( string kind ) { float lo = a.Float( kind + "Min" ), hi = a.Float( kind + "Max" ); return ((lo + hi) / 2, (hi - lo) / 2); }
		var (turns, travels, rest) = (Range( "Quat" ), Range( "Traj" ), Range( "Vec3" )); static bool Leads( string channel ) => channel?.Contains( "Trajectory" ) == true;
		// the channels are rotations, then translations, then single numbers; of each kind some move
		var moves = new bool[names.Length]; for ( int i = 0, c = 0; i < Count( "ConstChanMapSize" ); i++ ) for ( int n = 0; n < d[map + i]; n++, c++ ) if ( c < moves.Length ) moves[c] = i % 2 == 0;
		var moving = new List<string>(); int still = runs; Span<float> one = stackalloc float[4];
		for ( int c = 0; c < q + cq + v + cv; c++ )
		{
			if ( moves[c] ) { moving.Add( names[c] ); continue; }
			int parts = c < q + cq ? 4 : 3; var (middle, half) = parts == 4 ? turns : Leads( names[c] ) ? travels : rest;
			one.Clear(); for ( int i = 0; i < parts; i++ ) one[i] = middle + ((d[still++] is var at && at < palette.Length ? palette[at] : 0) * 2 - 1) * half;
			Put( names[c], 0, 1, one );
		}
		if ( moving.Count != q + v ) return false;
		var (low, wider) = Range( "Float" ); var tells = new List<string>();
		for ( int c = q + cq + v + cv; c < names.Length; c++ ) if ( moves[c] ) tells.Add( names[c] ); else { float value = low + ((d[still++] is var at && at < palette.Length ? palette[at] : 0) * 2 - 1) * wider; Number( names[c], null, _ => value ); }
		if ( tells.Count != f ) return false; var said = new float[f, sizes.Length * 8];

		const int step = 4; int block = d.Length - sizes.Sum(), wide = moving.Count * step; var all = new float[sizes.Length * 8 * wide]; Span<float> wave = stackalloc float[8]; Span<bool> there = stackalloc bool[8], plus = stackalloc bool[8];
		for ( int b = 0; b < sizes.Length; block += sizes[b], b++ )
		{
			int bit = 0, end = (sizes[b] - 3) * 8, last = block + sizes[b] - 1;
			for ( int n = 0; n < numbers; n++ )
			{
				int c = n < q * 4 ? n / 4 : n < q * 4 + v * 3 ? q + (n - q * 4) / 3 : -1, part = n < q * 4 ? n % 4 : (n - q * 4) % 3;
				int Width( int w ) => d[widths + n * 4 + w / 2] >> (w % 2 * 4) & 15;
				wave.Clear(); there.Clear();
				for ( int w = 0; w < 8; w++ ) if ( Width( w ) > 0 ) { there[w] = (d[last - (bit >> 3)] >> (bit & 7) & 1) == 1; if ( ++bit > end ) return false; }
				for ( int w = 0; w < 8; w++ ) if ( there[w] ) { plus[w] = (d[last - (bit >> 3)] >> (bit & 7) & 1) == 1; if ( ++bit > end ) return false; }
				for ( int w = 0; w < 8; w++ )
				{
					if ( !there[w] ) continue; int size = 0, bits = Width( w ); if ( bit + bits > end ) return false;
					for ( int i = 0; i < bits; i++, bit++ ) size |= (d[last - (bit >> 3)] >> (bit & 7) & 1) << i;
					wave[w] = plus[w] ? size : -size;
				}
				bool way = c >= q && Leads( moving[c] ); var (middle, half) = c < 0 ? (low, wider) : c < q ? turns : way ? travels : rest;
				float worth = half * (Root8 + d[block + (c < 0 ? 2 : c < q ? 0 : way ? 1 : 2)]) / 59130f;
				for ( int k = 0; k < 8; k++ )
				{
					float sum = wave[0]; for ( int w = 1; w < 8; w++ ) if ( wave[w] != 0 ) sum += wave[w] * Worth[w] * Cosines[k * 8 + w];
					if ( c < 0 ) said[n - q * 4 - v * 3, b * 8 + k] = middle + sum * worth; else all[(b * 8 + k) * wide + c * step + part] = middle + sum * worth;
				}
			}
		}
		// Some translations lie far from the others, and are kept nearer by taking something off: how many such; for each how many numbers on
		// from the last (translations counted as four), how many values, and these with the count of blocks over which the one passes into the next: a path that leads far off
		int extra = widths + numbers * 4, until = extra + Count( "VectorOffsetSize" ); float unit = a.Float( "VectorOffsetScale" ) / 127;
		if ( extra < until )
			for ( int e = d[extra++], at = 0; e > 0 && extra + 2 < until; e-- )
			{
				at += d[extra]; int values = d[extra + 1]; extra += 2; if ( q * step + at >= wide || values == 0 || extra + values * 2 - 1 > until ) return false;
				float off = (sbyte)d[extra++] * unit; int k = 0, total = sizes.Length * 8;
				for ( int i = 1; i < values; i++, extra += 2 )
				{
					int span = d[extra] * 8; float next = (sbyte)d[extra + 1] * unit;
					for ( int j = 0; j < span && k < total; j++, k++ ) all[k * wide + q * step + at] += off + (next - off) * j / span;
					off = next;
				}
				for ( ; k < total; k++ ) all[k * wide + q * step + at] += off;
			}
		// A last block that is not full holds the clip's LAST EIGHT keys: it begins again with keys the block before already has (measured 2026-12-24
		// over all 150 such clips of the city's package: the repeated keys agree within 0.6 deg; appended behind each other they jumped back in time
		// near their end, up to 7 keys). A clip of fewer than eight keys fills its only block up behind them.
		if ( count > 8 && count % 8 != 0 )
			for ( int k = count / 8 * 8, lap = 8 - count % 8; k < count; k++ )
			{
				Array.Copy( all, (k + lap) * wide, all, k * wide, wide );
				for ( int n = 0; n < f; n++ ) said[n, k] = said[n, k + lap];
			}
		for ( int c = 0; c < moving.Count; c++ ) Spread( moving[c], keys, all, c * step, wide, c < q );
		for ( int n = 0; n < f; n++ ) { int number = n; Number( tells[n], keys, k => said[number, k] ); }
		return true;
	}
	const float Root8 = 2.828427f;
	/// <summary>How much more one step of a faster wave is than one of the mean: with 0.847 + 1.369 times the root of its number all measured ones are met.</summary>
	static readonly float[] Worth = Enumerable.Range( 0, 8 ).Select( w => w == 0 ? 1 : (0.847f + 1.369f * MathF.Sqrt( w )) * 2 * 1.414214f ).ToArray();

	/// <summary>
	/// Plain keys: for each, all the rotations, then the translations (four numbers each), then the single numbers. What never
	/// changes is kept once, in the same order. MappingIndices lists the channels in that order: moving ones, then still ones.
	/// </summary>
	/// <summary>
	/// Keys stored as plain numbers (CurveAnimationAsset, codec "CURV"; 14 clips in the city package: the 64 cm climb, its start, inside
	/// corners, hang-free starts, the MAG rope pull-up). One number per scalar slot: rotations four slots each with three used, then
	/// translations four each, then single numbers one each; Consts fill the slots that never change (ConstOffsets), Values the others
	/// key by key (all ChannelOffsets of key 0, then key 1, ...: checked, the key-to-key change is 0.04 that way and 0.84 the other way);
	/// Keys are the keyed frames, numbers between keys are blended straight. A rotation's three numbers are angles turned into a
	/// quaternion with half-angle sines and cosines (0x142b251a0), in the order Z * Y * X (checked against the raw 32 cm climb: bones
	/// turned on two or more axes agree within 8.6 deg that way, 41 to 73 deg the other five ways). Only one keys block with one channel
	/// group is read (every curve clip in the package has that).
	/// </summary>
	bool ReadCurve( AntPackage.Item a, string[] names )
	{
		int nr = a.Int( "NumRotations" ), nv = a.Int( "NumVectors" ), nf = a.Int( "NumFloats" );
		var values = a.Floats( "Values" ); var keys = a.Ints( "Keys" ); var consts = a.Floats( "Consts" ); var constAt = a.Ints( "ConstOffsets" ); var at = a.Ints( "ChannelOffsets" );
		if ( a.Items( "KeysBlocks" ).Length != 1 || a.Items( "ChannelGroups" ).Length != 1 || keys.Length == 0 || values.Length < keys.Length * at.Length ) return false;
		int slots = (nr + nv) * 4 + nf; var frames = new float[keys.Length][];
		for ( int k = 0; k < keys.Length; k++ )
		{
			var f = frames[k] = new float[slots];
			for ( int i = 0; i < consts.Length && i < constAt.Length; i++ ) if ( constAt[i] >= 0 && constAt[i] < slots ) f[constAt[i]] = consts[i];
			for ( int j = 0; j < at.Length; j++ ) if ( at[j] >= 0 && at[j] < slots ) f[at[j]] = values[k * at.Length + j];
		}
		Frames = keys[^1] + 1;
		float Slot( int frame, int slot )
		{
			int k = 0; while ( k < keys.Length - 1 && keys[k + 1] <= frame ) k++;
			if ( keys[k] >= frame || k == keys.Length - 1 ) return frames[k][slot];
			float share = (frame - keys[k]) / (float)(keys[k + 1] - keys[k]); return frames[k][slot] + (frames[k + 1][slot] - frames[k][slot]) * share;
		}
		Span<float> v = stackalloc float[4];
		for ( int c = 0; c < nr + nv && c < names.Length; c++ )
		{
			var channel = names[c]; if ( channel is null ) continue; bool rotation = c < nr;
			for ( int t = 0; t < Frames; t++ )
			{
				float x = Slot( t, c * 4 ), y = Slot( t, c * 4 + 1 ), z = Slot( t, c * 4 + 2 );
				if ( rotation )
				{
					var q = Quaternion.CreateFromAxisAngle( Vector3.UnitZ, z ) * Quaternion.CreateFromAxisAngle( Vector3.UnitY, y ) * Quaternion.CreateFromAxisAngle( Vector3.UnitX, x );
					v[0] = q.X; v[1] = q.Y; v[2] = q.Z; v[3] = q.W;
				}
				else { v[0] = x; v[1] = y; v[2] = z; v[3] = 0; }
				Put( channel, t, Frames, v );
			}
		}
		for ( int c = 0; c < nf && nr + nv + c < names.Length; c++ ) { int slot = (nr + nv) * 4 + c; var ks = new int[Frames]; for ( int t = 0; t < Frames; t++ ) ks[t] = t; Number( names[nr + nv + c], ks, t => Slot( t, slot ) ); }
		return true;
	}

	bool ReadRaw( AntPackage.Item a, string[] names )
	{
		var order = a.Ints( "MappingIndices" ); var keys = a.Ints( "KeyTimes" ); var data = a.Floats( "Data" ); var still = a.Floats( "ConstData" );
		int q = a.Int( "QuatCount" ), v = a.Int( "Vec3Count" ), f = a.Int( "FloatCount" ), cq = a.Int( "ConstQuatCount" ), cv = a.Int( "ConstVec3Count" );
		int key = (q + v) * 4 + (f + 3) / 4 * 4;                // a key is filled up to whole fours
		if ( keys.Length == 0 || data.Length < key * keys.Length || order.Length < q + v + f + cq + cv ) return false;
		Frames = keys[^1] + 1;
		string Channel( int i ) => order[i] < names.Length ? names[order[i]] : null;
		for ( int c = 0; c < q + v; c++ ) Spread( Channel( c ), keys, data, c * 4, key, c < q );
		for ( int c = 0; c < cq + cv; c++ ) Put( Channel( q + v + f + c ), 0, 1, still.AsSpan( c * 4, 4 ) );
		for ( int c = 0; c < f; c++ ) { int number = (q + v) * 4 + c; Number( Channel( q + v + c ), keys, k => data[k * key + number] ); }
		for ( int c = q + v + f + cq + cv, n = (cq + cv) * 4; c < order.Length && n < still.Length; c++, n++ ) { float value = still[n]; Number( Channel( c ), null, _ => value ); }
		return true;
	}

	public Quaternion? Rotation( string bone, int frame ) => Rotations.TryGetValue( bone, out var all ) ? all[all.Length == 1 ? 0 : frame] : null;
	public Vector3? Translation( string bone, int frame ) => Translations.TryGetValue( bone, out var all ) ? all[all.Length == 1 ? 0 : frame] : null;

	/// <summary>A skeleton's bones in one frame, relative to their parents; what the clip leaves out is as its rig has it, else as it was modelled.</summary>
	public Matrix4x4[] Pose( Skeleton s, int frame )
	{
		var pose = new Matrix4x4[s.Bones.Length];
		for ( int i = 0; i < pose.Length; i++ )
		{
			var b = s.Bones[i];
			pose[i] = (Rotation( b, frame ) ?? (Defaults.Turns.TryGetValue( b, out var dq ) ? dq : null)) is { } q ? Matrix4x4.CreateFromQuaternion( q ) : s.Local[i] with { Translation = Vector3.Zero };
			pose[i].Translation = Translation( b, frame ) ?? (Defaults.Moves.TryGetValue( b, out var dt ) ? dt : s.Local[i].Translation);
		}
		return pose;
	}
}
