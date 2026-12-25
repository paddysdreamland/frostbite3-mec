using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

/// <summary>A piece of sound as plain samples: 16 bits, the channels of one moment together.</summary>
public sealed class SoundSamples
{
	public int Rate, Channels;
	public short[] Data;
	public float Seconds => (float)Data.Length / Channels / Rate;
}

/// <summary>
/// SoundWaveAssets: each has variations to pick from, and every variation is segments of EA's sound stream. Of the game's 4,987, 4,910 are
/// in its simple ADPCM (codec 4) and read here. 76 are in its MPEG layer 3 (codec 6: newscasts, speeches, the cutscenes' music and that of
/// one mission), which <see cref="Layer3"/> decodes, all at once here or from any place on (<see cref="SoundReel"/>). The one that is left,
/// Faith's fall to her death, is samples as they are (codec 2).
/// </summary>
public static class Sounds
{
	/// <summary>
	/// Its variations, of one that is spoken only those in English: 3,435 waves hold seven languages one after another, and all of them were
	/// taken for variations to pick from until 2026-12-17. Where English is not installed the first language that is.
	/// </summary>
	static IEnumerable<EbxObject> Spoken( FrostbiteFileSystem fs, EbxObject root )
	{
		var all = root.List( "RuntimeVariations" ).OfType<EbxObject>().ToList(); var tongues = root.List( "Localization" ).OfType<EbxObject>().ToList(); if ( tongues.Count < 2 ) return all;
		string Tongue( EbxObject l ) => l["Language"] is EbxPointer { Kind: EbxPointerKind.External } q && fs.ReadEbx( q.FileGuid )?.Objects.FirstOrDefault( o => o?.InstanceGuid == q.InstanceGuid ) is { } o ? o["Name"]?.ToString() : null;
		var chunks = root.List( "Chunks" ).OfType<EbxObject>().ToList();
		bool There( EbxObject l ) => Convert.ToInt32( l["FirstVariationIndex"] ) is var i && i < all.Count && Convert.ToInt32( all[i]["ChunkIndex"] ) is var c && c < chunks.Count && chunks[c]["ChunkId"] is Guid id && fs.Chunks.ContainsKey( id );
		var mine = tongues.Where( There ).OrderBy( l => Tongue( l ) == "English" ? 0 : 1 ).FirstOrDefault(); if ( mine is null ) return all;
		return all.Skip( Convert.ToInt32( mine["FirstVariationIndex"] ) ).Take( Convert.ToInt32( mine["VariationCount"] ) );
	}

	/// <summary>All variations of a wave.</summary>
	public static List<SoundSamples> Read( FrostbiteFileSystem fs, string wave )
	{
		var result = new List<SoundSamples>();
		if ( fs.ReadEbx( wave )?.Root is not { Type: "SoundWaveAsset" } root ) return result;
		var chunks = root.List( "Chunks" ).OfType<EbxObject>().ToList(); var segments = root.List( "Segments" ).OfType<EbxObject>().ToList(); var read = new Dictionary<int, byte[]>();
		foreach ( var v in Spoken( fs, root ) )
		{
			int chunk = v.Get<int>( "ChunkIndex", Convert.ToInt32( v["ChunkIndex"] ) ), first = Convert.ToInt32( v["FirstSegmentIndex"] ), count = Convert.ToInt32( v["SegmentCount"] );
			if ( chunk >= chunks.Count ) continue;
			if ( !read.TryGetValue( chunk, out var data ) ) read[chunk] = data = chunks[chunk]["ChunkId"] is Guid id && fs.Chunks.TryGetValue( id, out var entry ) ? fs.Read( entry ) : null;
			if ( data is null ) continue;
			var parts = Enumerable.Range( first, count ).Where( i => i < segments.Count ).Select( i => Decode( data, (int)Convert.ToUInt32( segments[i]["SamplesOffset"] ) ) ).Where( x => x is not null ).ToList();
			if ( parts.Count == 0 ) continue;
			result.Add( parts.Count == 1 ? parts[0] : new() { Rate = parts[0].Rate, Channels = parts[0].Channels, Data = parts.Where( p => p.Rate == parts[0].Rate && p.Channels == parts[0].Channels ).SelectMany( p => p.Data ).ToArray() } );
		}
		return result;
	}

	/// <summary>A wave's variations without reading them yet, each decoded when asked for. Null when there is none.</summary>
	public static SoundPieces Open( FrostbiteFileSystem fs, string wave )
	{
		if ( fs.ReadEbx( wave )?.Root is not { Type: "SoundWaveAsset" } root ) return null;
		var chunks = root.List( "Chunks" ).OfType<EbxObject>().ToList(); var segments = root.List( "Segments" ).OfType<EbxObject>().ToList();
		var pieces = new SoundPieces { fs = fs, Selection = root["Selection"]?.ToString() is { } how ? how[(how.LastIndexOf( '_' ) + 1)..] : "Random", History = root["VariationHistoryCount"] is IConvertible h ? Convert.ToInt32( h ) : 0, PreferAvailable = root["PreferAvailableVariations"] is IConvertible p && Convert.ToBoolean( p ) };
		var weights = new List<float>();
		foreach ( var v in Spoken( fs, root ) )
		{
			int chunk = Convert.ToInt32( v["ChunkIndex"] ), first = Convert.ToInt32( v["FirstSegmentIndex"] ), count = Convert.ToInt32( v["SegmentCount"] );
			if ( chunk >= chunks.Count || chunks[chunk]["ChunkId"] is not Guid id ) continue;
			pieces.parts.Add( (id, Enumerable.Range( first, count ).Where( i => i < segments.Count ).Select( i => (int)Convert.ToUInt32( segments[i]["SamplesOffset"] ) ).ToArray()) );
			pieces.loops.Add( (v["FirstLoopSegmentIndex"] is IConvertible fl ? Convert.ToInt32( fl ) : 0, v["LastLoopSegmentIndex"] is IConvertible ll ? Convert.ToInt32( ll ) : 0) );
			weights.Add( v["Weight"] is IConvertible w ? Convert.ToSingle( w ) : 100 );
		}
		pieces.Weights = weights.ToArray();
		return pieces.parts.Count > 0 ? pieces : null;
	}

	/// <summary>One stream in EA's MPEG layer 3, version 2. Null for another codec.</summary>
	public static Layer3 DecodeLayer3( byte[] d, int at )
	{
		uint U( int o ) => (uint)(d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]); Layer3 sound = null;
		while ( at + 4 <= d.Length )
		{
			int kind = d[at], size = (int)(U( at ) & 0xFFFFFF); if ( size < 4 || at + size > d.Length || kind == 0x45 ) break;
			if ( kind == 0x48 ) { if ( sound is not null ) break; uint what = U( at + 4 ); int channels = (int)(what >> 18 & 63) + 1; if ( (what >> 24 & 15) != 6 || channels > 2 ) return null; sound = new( (int)(what & 0x3FFFF), channels ) { Total = (int)(U( at + 8 ) & 0x1FFFFFFF) }; }
			else if ( kind == 0x44 ) sound?.AddNew( d, at + 8, at + size );
			at += size;
		}
		return sound;
	}

	const int FrameBytes = 76, FrameSamples = 128;

	/// <summary>One stream: blocks of a kind and a size; 'H' says what it is, 'D' holds sound, 'E' ends it. Big-endian. Null for another codec.</summary>
	public static SoundSamples Decode( byte[] d, int at )
	{
		uint U( int o ) => (uint)(d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]);
		SoundSamples sound = null; int written = 0, codec = 4;
		while ( at + 4 <= d.Length )
		{
			int kind = d[at], size = (int)(U( at ) & 0xFFFFFF);
			if ( size < 4 || at + size > d.Length ) break;
			if ( kind == 0x48 )
			{
				if ( sound is not null ) break;             // the next one
				uint what = U( at + 4 ), length = U( at + 8 );
				codec = (int)(what >> 24 & 15); if ( codec == 6 ) return DecodeLayer3( d, at )?.Samples(); if ( codec is not (2 or 4) ) return null;
				sound = new() { Channels = (int)(what >> 18 & 63) + 1, Rate = (int)(what & 0x3FFFF) }; sound.Data = new short[(length & 0x1FFFFFFF) * sound.Channels];
			}
			else if ( kind == 0x44 && sound is not null )
			{
				int samples = (int)U( at + 4 ); if ( codec == 2 ) for ( int i = written * sound.Channels, o = at + 8; i < (written + samples) * sound.Channels && i < sound.Data.Length && o + 2 <= at + size; i++, o += 2 ) sound.Data[i] = (short)(d[o] << 8 | d[o + 1]);
				else
				for ( int frame = 0; frame * FrameSamples < samples; frame++ )
					for ( int c = 0; c < sound.Channels; c++ )
					{
						int from = at + 8 + (frame * sound.Channels + c) * FrameBytes;
						if ( from + FrameBytes > at + size ) break;
						Frame( d.AsSpan( from, FrameBytes ), sound.Data, (written + frame * FrameSamples) * sound.Channels + c, sound.Channels );
					}
				written += samples;
			}
			else if ( kind == 0x45 ) break;
			at += size;
		}
		return sound;
	}

	// how much of the last sample and the one before goes on into the next
	static readonly float[] Last = [0, 0.9375f, 1.796875f, 1.53125f], Before = [0, 0, -0.8125f, -0.859375f];

	/// <summary>
	/// 128 samples of one channel in four runs of 32. A run begins with its first two samples, twelve bits each, with the filter
	/// and the scale in the bits left over; then thirty steps of four bits, the runs' side by side.
	/// </summary>
	static void Frame( ReadOnlySpan<byte> f, short[] to, int at, int stride )
	{
		for ( int run = 0; run < 4; run++ )
		{
			short a = BitConverter.ToInt16( f[(run * 4)..] ), b = BitConverter.ToInt16( f[(run * 4 + 2)..] );
			int filter = a & 3, shift = b & 15; float before = (short)(a & 0xFFF0), last = (short)(b & 0xFFF0);
			Put( to, at + run * 32 * stride, before ); Put( to, at + (run * 32 + 1) * stride, last );
			for ( int i = 0; i < 30; i++ )
			{
				int pair = f[16 + i / 2 * 4 + run], nibble = (i & 1) == 0 ? pair >> 4 : pair & 15;
				float step = (short)(nibble << 12) >> shift, now = Math.Clamp( step + last * Last[filter] + before * Before[filter], -32768, 32767 );
				before = last; last = now;
				Put( to, at + (run * 32 + 2 + i) * stride, now );
			}
		}
	}

	static void Put( short[] to, int at, float value ) { if ( at < to.Length ) to[at] = (short)MathF.Round( value ); }
}

/// <summary>A wave's variations, decoded one at a time (<see cref="Sounds.Open"/>).</summary>
public sealed class SoundPieces
{
	internal FrostbiteFileSystem fs; internal readonly List<(Guid Chunk, int[] Offsets)> parts = new();
	public int Count => parts.Count;
	/// <summary>
	/// How the game picks the next take, all from the wave (SoundWaveAsset): Selection is Shuffle (1,142 of the 1,818 waves with more than one
	/// take), Random (503) or Sequential (173); VariationHistoryCount is 3 in every one; Weight is 100 for every take; PreferAvailableVariations
	/// is set in all of them. Until 2026-12-19 every take was picked at random, Sequential ones too. See <see cref="SoundShelf.Choose"/>.
	/// </summary>
	public string Selection = "Random"; public int History; public bool PreferAvailable; public float[] Weights = [];

	/// <summary>
	/// Each take's loop region (FirstLoopSegmentIndex, LastLoopSegmentIndex, counted in the take). A take can be several segments: intro ones
	/// before the region, the region, outro ones after it (37 of the game's 4,987 waves; 59 of its 1,099 samplers play such a wave). The game's
	/// sampler plays them one segment at a time, never all in a row: traced 2026-12-22 in the user's dump (start 0x142fea840, next 0x142ff1c90,
	/// outro 0x142feab10, a segment 0x142feb050, its random 0x142a8c8a0 with both ends in). <see cref="Read"/> runs them together, which only
	/// the ambience's own pieces still use. Until 2026-12-22 the samplers did too: the run bass sweetener (one take of twelve 0.09-0.15 s
	/// hits, a pool) came out as a 1.47 s pulsing rumble on every run step and landing, "like a heartbeat"; the game plays its first hit only.
	/// </summary>
	internal readonly List<(int First, int Last)> loops = new();
	public int Segments( int take ) => parts[take].Offsets.Length;
	bool Has( int take, int segment ) => segment >= 0 && segment < parts[take].Offsets.Length && parts[take].Offsets[segment] != -1;
	(int First, int Last) Loop( int take ) { int end = Math.Max( Segments( take ) - 1, 0 ); var (f, l) = loops[take]; f = Math.Clamp( f, 0, end ); return (f, Math.Clamp( l, f, end )); }

	/// <summary>The segment a play begins with: one of the intro segments at random, when the take has some and its first has samples; else the loop region's first.</summary>
	public int Start( int take, Random random ) { var (first, _) = Loop( take ); return first > 0 && Has( take, 0 ) ? random.Next( 0, first ) : first; }

	/// <summary>
	/// The segment a looping play goes on with when one ends: the loop region's next, round again after its last (an intro segment goes on
	/// with the region's first). With the sampler's ShuffleSegments, any of the region at random, but not the one that just played: then the
	/// region's (just played + 1) modulo its length, as the game counts it. A take of one segment instead loops that segment itself.
	/// </summary>
	public int Next( int take, int now, bool shuffle, Random random )
	{
		var (first, last) = Loop( take ); int n = last - first + 1, r;
		if ( shuffle ) { r = random.Next( 0, n ); if ( first + r == now ) r = (now + 1) % n; }
		else r = now >= first ? (now - first + 1) % n : 0;
		return first + r;
	}

	/// <summary>The segment a release plays out with: one of the outro segments at random, when the take has some and its last has samples; else -1.</summary>
	public int Outro( int take, Random random ) { var (_, last) = Loop( take ); int end = Segments( take ) - 1; return last < end && Has( take, end ) ? random.Next( last + 1, end + 1 ) : -1; }

	/// <summary>One segment of a take, decoded.</summary>
	public SoundSamples ReadSegment( int take, int segment )
	{
		if ( !Has( take, segment ) || !fs.Chunks.TryGetValue( parts[take].Chunk, out var entry ) ) return null;
		return Sounds.Decode( fs.Read( entry ), parts[take].Offsets[segment] );
	}
	/// <summary>A take in EA's MPEG layer 3, its first segment (none has more), not decoded yet. Null when it is in another codec.</summary>
	public Layer3 ReadLayer3( int take ) => Has( take, 0 ) && fs.Chunks.TryGetValue( parts[take].Chunk, out var entry ) ? Sounds.DecodeLayer3( fs.Read( entry ), parts[take].Offsets[0] ) : null;

	/// <summary>The takes played last, the latest at the end, and where a sequence goes on.</summary>
	internal readonly List<int> played = new(); internal int next;

	public SoundSamples Read( int i )
	{
		if ( !fs.Chunks.TryGetValue( parts[i].Chunk, out var entry ) ) return null;
		var data = fs.Read( entry ); var all = parts[i].Offsets.Select( o => Sounds.Decode( data, o ) ).Where( x => x is not null ).ToList();
		if ( all.Count <= 1 ) return all.FirstOrDefault();
		return new() { Rate = all[0].Rate, Channels = all[0].Channels, Data = all.Where( p => p.Rate == all[0].Rate && p.Channels == all[0].Channels ).SelectMany( p => p.Data ).ToArray() };
	}
}

/// <summary>
/// A recording heard from any place on, its channels as one: all of it in memory, or, in MPEG layer 3 (newscasts of four minutes and more),
/// only the second being heard and the next, each decoded on another thread. Read on one thread.
/// </summary>
public sealed class SoundReel
{
	readonly SoundSamples whole; readonly Layer3 parts; readonly Func<Func<SoundSamples>, System.Threading.Tasks.Task<SoundSamples>> run;
	System.Threading.Tasks.Task<SoundSamples> coming; long comes = -1, has = -1; short[] second;
	public int Rate => parts?.Rate ?? whole.Rate;
	int Channels => parts?.Channels ?? whole.Channels;
	public long Length => parts?.Length ?? whole.Data.Length / whole.Channels;

	SoundReel( SoundSamples whole, Layer3 parts, Func<Func<SoundSamples>, System.Threading.Tasks.Task<SoundSamples>> run ) => (this.whole, this.parts, this.run) = (whole, parts, run);

	/// <summary>A wave's first take. Null when it cannot be read.</summary>
	/// <param name="run">starts a job on another thread</param>
	public static SoundReel Open( FrostbiteFileSystem fs, string wave, Func<Func<SoundSamples>, System.Threading.Tasks.Task<SoundSamples>> run )
	{
		if ( Sounds.Open( fs, wave ) is not { } takes ) return null; if ( takes.ReadLayer3( 0 ) is { Length: > 0, Rate: > 0 } parts ) return new( null, parts, run );
		return takes.Read( 0 ) is { Data.Length: > 0, Rate: > 0 } whole ? new( whole, null, run ) : null;
	}

	/// <summary>The samples from one on, nothing before the first and after the last. How many there are already: fewer than asked for while the rest is decoded.</summary>
	/// <param name="round">where it starts over, which the next second is made ready for</param>
	public int Read( long from, Span<float> to, long round )
	{
		for ( int i = 0; i < to.Length; i++ )
		{
			long at = from + i; if ( at < 0 || at >= Length ) { to[i] = 0; continue; } short[] data = whole?.Data;
			if ( parts is not null ) { long n = at / Rate; if ( n != has && !Take( n, round ) ) return i; data = second; at -= n * Rate; }
			float x = 0; for ( int c = 0; c < Channels; c++ ) x += data[at * Channels + c]; to[i] = x / Channels;
		}
		return to.Length;
	}

	bool Take( long n, long round )
	{
		if ( coming is { IsCompleted: false } ) return false;
		if ( comes != n || coming is null ) { Ask( n ); return false; }
		second = coming.IsCompletedSuccessfully && coming.Result is { } made ? made.Data : new short[Rate * Channels]; has = n; Ask( (n + 1) * Rate < Math.Min( round, Length ) ? n + 1 : 0 ); return true;
	}

	void Ask( long n ) { comes = n; coming = run( () => { var part = new SoundSamples { Rate = Rate, Channels = Channels, Data = new short[Rate * Channels] }; parts.Read( n * Rate, part.Data ); return part; } ); }
}

/// <summary>
/// A sound's samples in the order they are heard, without end: the pieces of one recording in turn from a random place, its end
/// faded into its beginning; or one variation over and over; or, for a sound that does not loop, one variation once. Only the
/// piece being heard and the next are in memory. Made on one thread, decoded on others.
/// </summary>
public sealed class SoundFeed
{
	readonly SoundPieces pieces; readonly AmbientSound sound; readonly Func<Func<SoundSamples>, System.Threading.Tasks.Task<SoundSamples>> run;
	System.Threading.Tasks.Task<SoundSamples> now, next; int piece, frame; bool ended; readonly float startAt;
	float b0, b1, b2, a1, a2; float[] z1, z2;   // the patch's high-pass
	float c0, c1, c2, d1, d2, cut; float[] y1, y2;   // and a low-pass that can change as it plays

	/// <summary>Nothing above this many hertz from the next moments on; 20,000 and more leave everything.</summary>
	public float LowPass
	{
		set
		{
			if ( Rate == 0 || MathF.Abs( value - cut ) < cut * 0.02f ) return;
			cut = value; if ( value >= 20000 ) { c0 = 0; return; }
			float w = 2 * MathF.PI * MathF.Min( value, Rate * 0.45f ) / Rate, c = MathF.Cos( w ), alpha = MathF.Sin( w ) / MathF.Sqrt( 2 ), a0 = 1 + alpha;
			c0 = c2 = (1 - c) / 2 / a0; c1 = (1 - c) / a0; d1 = -2 * c / a0; d2 = (1 - alpha) / a0;
		}
	}

	public int Channels { get; private set; }
	public int Rate { get; private set; }
	public bool Ended => ended;
	/// <summary>The first piece is there, or never will be (Ended).</summary>
	public bool Ready { get { if ( Channels > 0 || ended ) return true; if ( !now.IsCompleted ) return false; Begin(); return true; } }

	public SoundFeed( SoundPieces pieces, AmbientSound sound, Random random, Func<Func<SoundSamples>, System.Threading.Tasks.Task<SoundSamples>> run )
	{
		(this.pieces, this.sound, this.run) = (pieces, sound, run); piece = random.Next( pieces.Count ); startAt = sound.Looping ? random.NextSingle() : 0;
		int p = piece; now = run( () => pieces.Read( p ) );
	}

	void Begin()
	{
		if ( Result( now ) is not { Data.Length: > 0 } s ) { ended = true; return; }
		(Channels, Rate) = (s.Channels, s.Rate); frame = (int)(startAt * (Frames( s ) - 1)); z1 = new float[Channels]; z2 = new float[Channels]; y1 = new float[Channels]; y2 = new float[Channels];
		if ( sound.HighPass > 0 )
		{
			// second order, no resonance
			float w = 2 * MathF.PI * sound.HighPass / Rate, c = MathF.Cos( w ), alpha = MathF.Sin( w ) / MathF.Sqrt( 2 ), a0 = 1 + alpha;
			b0 = b2 = (1 + c) / 2 / a0; b1 = -(1 + c) / a0; a1 = -2 * c / a0; a2 = (1 - alpha) / a0;
		}
		Ahead();
	}

	static SoundSamples Result( System.Threading.Tasks.Task<SoundSamples> t ) => t.IsCompletedSuccessfully ? t.Result : null;
	static int Frames( SoundSamples s ) => s.Data.Length / s.Channels;
	void Ahead() { if ( !sound.Looping ) return; if ( !sound.Divisible || pieces.Count == 1 ) { next = now; return; } int p = (piece + 1) % pieces.Count; next = run( () => pieces.Read( p ) ); }

	/// <summary>The next moments, one row per channel, each `count` long from `at`. Fewer than asked for while the next piece is not decoded yet, or at the end.</summary>
	public int Read( short[][] rows, int at, int count )
	{
		int done = 0;
		while ( done < count && !ended && now.IsCompleted )
		{
			if ( Result( now ) is not { } s || s.Channels != Channels ) { ended = true; break; }
			int frames = Frames( s );
			// the end of the recording into its beginning: the last piece ends early, the first starts that much later
			bool last = sound.Looping && (!sound.Divisible || piece == pieces.Count - 1); int cross = last ? Math.Min( (int)(sound.CrossFade * Rate), frames / 4 ) : 0;
			if ( frame >= frames )
			{
				if ( !sound.Looping ) { ended = true; break; }
				if ( next is null || !next.IsCompleted ) break;
				now = next; if ( sound.Divisible ) piece = (piece + 1) % pieces.Count; frame = cross; Ahead(); continue;
			}
			int run = Math.Min( count - done, frame < frames - cross ? frames - cross - frame : frames - frame ); SoundSamples into = null;
			if ( cross > 0 && frame >= frames - cross ) { if ( next is null || !next.IsCompleted ) break; into = Result( next ); if ( into is null || into.Channels != Channels || Frames( into ) < cross ) { frame = frames; continue; } }
			for ( int c = 0; c < Channels; c++ )
			{
				var row = rows[c]; float p = z1[c], q = z2[c], g = y1[c], h = y2[c];
				for ( int i = 0; i < run; i++ )
				{
					float x = s.Data[(frame + i) * Channels + c];
					if ( into is not null ) { int k = frame + i - (frames - cross); float t = (k + .5f) / cross * MathF.PI / 2; x = x * MathF.Cos( t ) + into.Data[k * Channels + c] * MathF.Sin( t ); }
					if ( b0 > 0 ) { float y = b0 * x + p; p = b1 * x - a1 * y + q; q = b2 * x - a2 * y; x = y; }
					if ( c0 > 0 ) { float y = c0 * x + g; g = c1 * x - d1 * y + h; h = c2 * x - d2 * y; x = y; }
					row[at + done + i] = (short)Math.Clamp( x, -32768, 32767 );
				}
				(z1[c], z2[c], y1[c], y2[c]) = (p, q, g, h);
			}
			frame += run; done += run;
		}
		return done;
	}
}
