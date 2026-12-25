using System;
using System.Collections.Generic;
using static Frostbite3.Formats.Layer3Numbers;

namespace Frostbite3.Formats;

/// <summary>
/// A recording in EA's "EALayer3", decoded from any place on. It is MPEG 1 layer 3 (ISO 11172-3) in frames of its own: every granule (576
/// samples) has the contents of an MPEG granule in the usual order, bit for bit, behind a head that says rate and channels again, but no
/// sync, no bit rate and no use of an earlier frame's bits. Version 1 is in the cutscenes, one channel by itself (<see cref="Movie"/>);
/// version 2 in 76 of the recordings (codec 6: the cutscenes' music, newscasts, speeches). Both can bring samples as they are, where a
/// decoder has not found its feet yet. Only the packed bits are kept: a newscast is 8 MB so, and 47 MB as samples. Not from two threads at once.
/// </summary>
public sealed class Layer3( int rate, int channels )
{
	const int Granule = 576;
	public int Rate => rate;
	public int Channels => channels;
	/// <summary>How many samples later the decoder's sound comes than the recording's.</summary>
	public int Late { get; private set; }
	/// <summary>Samples of a channel in all, where that is known (<see cref="Total"/>); else what the granules hold.</summary>
	public int Length => Total > 0 ? Total : Math.Max( frames.Count * Granule - Late, 0 );
	public int Total;
	/// <summary>How often a channel's share of a granule did not come out to the bit: never, in any of the game's recordings and cutscenes.</summary>
	public int Odd { get; private set; }

	/// <summary>Where a granule begins in <see cref="bits"/> (-1: it is not one), and the samples it brings as they are: where they begin, how many, and their place among its 576.</summary>
	readonly record struct Frame( int At, int Plain, int Count, int Place );
	readonly List<Frame> frames = new(); byte[] bits = new byte[1 << 16]; int used; bool begun;

	int Keep( byte[] d, int from, int count ) { if ( used + count + 16 > bits.Length ) Array.Resize( ref bits, Math.Max( bits.Length * 2, used + count + 16 ) ); Buffer.BlockCopy( d, from, bits, used, count ); used += count; return used - count; }

	/// <summary>A granule's bytes; 0 when it is not one of this recording's kind.</summary>
	int Size( byte[] d, int from, int end )
	{
		if ( end - from < 1 + channels * 8 ) return 0;
		int one = d[from]; if ( one >> 6 != 3 || (one >> 4 & 3) == 3 || (one >> 2 & 3) == 3 != (channels == 1) ) return 0;   // MPEG 1, a rate, the channels
		int bit = from * 8 + 9 + ((d[from + 1] & 0x80) != 0 ? channels * 4 : 0), all = bit - from * 8 + channels * 59;
		for ( int c = 0; c < channels; c++, bit += 59 ) all += (int)(Look( d, bit ) >> 20);
		int size = (all + 7) / 8; return from + size > end ? 0 : size;
	}

	/// <summary>The next 25 bits and more, the first at the top.</summary>
	static uint Look( byte[] d, int bit ) { int o = bit >> 3; return (uint)(d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]) << (bit & 7); }

	/// <summary>
	/// Version 1, a row of granules: 0 and a granule; or EE, two counts, that many samples as they are, and a granule. The first EE says where
	/// the recording begins: 47 samples, then the granule, while the two before it count for nothing. So a decoder's sound comes 2 x 576
	/// - 47 = 1105 samples late (576 of the encoder's, 529 of a decoder's), and with that off every cutscene's sound is as long as its film.
	/// </summary>
	public void AddOld( byte[] d, int at, int end )
	{
		while ( at + 2 <= end )
		{
			if ( d[at] == 0xEE )
			{
				if ( at + 5 > end ) return; int count = d[at + 3] << 8 | d[at + 4], from = at + 5; if ( from + count * 2 * channels > end ) return;
				if ( !begun ) (begun, Late) = (true, Math.Max( frames.Count * Granule - count, 0 )); at = from + count * 2 * channels;
			}
			else if ( d[at] == 0 ) at++; else return;
			int size = Size( d, at, end ); if ( size == 0 ) return; frames.Add( new( Keep( d, at, size ), 0, 0, 0 ) ); at += size;
		}
	}

	/// <summary>
	/// Version 2, a row of frames: a size, whether it brings samples as they are and where they go in its 576, the granule, those samples.
	/// Every frame counts for 576, and the first two bring all of theirs: what a decoder makes of the third goes on from them to the sample
	/// (tried on six recordings loud enough there), so nothing is late here.
	/// </summary>
	public void AddNew( byte[] d, int at, int end )
	{
		while ( at + 2 <= end )
		{
			int head = d[at] << 8 | d[at + 1], size = head & 0xFFF, from = at + 2, common = size - 2, count = 0, place = 0; if ( size < 2 || at + size > end ) return;
			if ( (head & 0x8000) != 0 ) { if ( size < 6 ) return; uint more = Look( d, from * 8 ); from += 4; place = (int)(more >> 20 & 1023); count = (int)(more >> 10 & 1023); common = (int)(more & 1023); }
			if ( from + common + count * 2 * channels > at + size || place + count > Granule ) count = 0;
			int bytes = from + common > at + size ? 0 : Size( d, from, from + common );
			frames.Add( new( bytes == 0 ? -1 : Keep( d, from, bytes ), count == 0 ? 0 : Keep( d, from + common, count * 2 * channels ), count, place ) ); at += size;
		}
	}

	// ---- reading ----

	readonly short[] row = new short[Granule * channels]; int now = -1;

	/// <summary>The samples from one on, the channels of a moment together; nothing before the first and after the last. In a row they cost what they are; after a jump, three granules more.</summary>
	public void Read( long from, Span<short> to )
	{
		for ( int i = 0; i < to.Length; )
		{
			long at = from + i / channels; if ( at < 0 || at >= Length ) { to[i++] = 0; continue; }
			at += Late; int g = (int)(at / Granule), skip = (int)(at % Granule) * channels; if ( g >= frames.Count ) { to[i++] = 0; continue; }
			if ( g != now ) Turn( g ); int count = (int)Math.Min( Math.Min( row.Length - skip, to.Length - i ), (Length + (long)Late - at) * channels ); row.AsSpan( skip, count ).CopyTo( to[i..] ); i += count;
		}
	}

	/// <summary>All of it.</summary>
	public SoundSamples Samples() { var all = new SoundSamples { Rate = rate, Channels = channels, Data = new short[Length * channels] }; Read( 0, all.Data ); return all; }

	void Turn( int g )
	{
		if ( now < 0 || g != now + 1 )
		{
			// a granule's samples need the one before (its half that reaches over) and that one's again; a pair's second may take scale factors from its first
			now = Math.Max( g - 2, 0 ); if ( now > 0 && frames[now].At >= 0 && (bits[frames[now].At + 1] & 0x80) != 0 ) now--;
			foreach ( var c in state ) c.Forget(); for ( ; now < g; now++ ) Decode( frames[now] );
		}
		var f = frames[g]; Decode( f ); now = g;
		for ( int i = 0, o = f.Plain, p = f.Place * channels; i < f.Count * channels; i++, o += 2 ) row[p + i] = (short)(bits[o] << 8 | bits[o + 1]);
	}

	// ---- a granule ----

	sealed class Channel
	{
		public readonly int[] Scale = new int[39], Whole = new int[Granule + 4]; public readonly float[] Lines = new float[Granule], Over = new float[Granule], Bands = new float[Granule], Voice = new float[1024];
		/// <summary>The kind of its blocks (0 long, 1 before short ones, 2 three short, 3 after them), whether the lowest two bands are long all the same, and how many lines are not 0.</summary>
		public int Kind, Filled, Turn; public bool Mixed;
		public void Forget() { Array.Clear( Scale ); Array.Clear( Over ); Array.Clear( Voice ); }
	}
	readonly Channel[] state = Array.ConvertAll( new Channel[channels], _ => new Channel() );
	readonly int[] starts = Starts( LongBands[Speed( rate )] ), shortStarts = Starts( ShortBands[Speed( rate )] ); readonly float[] raw = new float[36], sum = new float[32], half = new float[32]; int bit;
	static int Speed( int rate ) => rate switch { 48000 => 1, 32000 => 2, _ => 0 };
	static int[] Starts( int[] widths ) { var s = new int[widths.Length + 1]; for ( int i = 0; i < widths.Length; i++ ) s[i + 1] = s[i] + widths[i]; return s; }

	int Take( int count ) { if ( count == 0 ) return 0; int v = (int)(Look( bits, bit ) >> (32 - count)); bit += count; return v; }

	void Decode( Frame f )
	{
		if ( f.At < 0 ) foreach ( var c in state ) { Array.Clear( c.Lines ); (c.Kind, c.Mixed, c.Filled) = (0, false, 0); }
		else
		{
			// the head: rate and channels again (6 bits), how the two channels are packed (2), whether it is a pair's second, and what that takes over
			bit = f.At * 8 + 6; int packed = Take( 2 ), second = Take( 1 ); Span<int> shares = stackalloc int[channels], side = stackalloc int[channels]; if ( second == 1 ) for ( int c = 0; c < channels; c++ ) shares[c] = Take( 4 );
			int main = bit + channels * 59; for ( int c = 0; c < channels; c++ ) { side[c] = bit; bit += 59; }
			for ( int c = 0; c < channels; c++ ) { int length = (int)(Look( bits, side[c] ) >> 20); Lines( state[c], side[c] + 12, main, main + length, shares[c] ); main += length; }
			// middle and side instead of left and right (the other way to pack two, by loudness alone, none of the game's recordings has)
			if ( channels == 2 && (packed & 2) != 0 )
			{
				float[] a = state[0].Lines, b = state[1].Lines; int filled = state[0].Filled = state[1].Filled = Math.Max( state[0].Filled, state[1].Filled );
				for ( int i = 0; i < filled; i++ ) { float m = a[i], s = b[i]; a[i] = (m + s) * Root; b[i] = (m - s) * Root; }
			}
		}
		for ( int c = 0; c < channels; c++ ) { Mend( state[c] ); Unfold( state[c] ); for ( int i = 0; i < 18; i++ ) Speak( state[c], i, i * 32 * channels + c ); }
	}

	const float Root = 0.70710678f;

	/// <summary>One channel's 576 lines: its settings (47 bits), its scale factors, the packed numbers, and those as loud as they were.</summary>
	void Lines( Channel c, int side, int main, int end, int shares )
	{
		bit = side; int big = Math.Min( Take( 9 ) * 2, Granule ), gain = Take( 8 ) - 210, sizes = Take( 4 ), kind = 0, first, next; bool mixed = false; Span<int> table = stackalloc int[3], less = stackalloc int[3];
		if ( Take( 1 ) == 1 ) { kind = Take( 2 ); mixed = Take( 1 ) == 1; table[0] = Take( 5 ); table[1] = Take( 5 ); for ( int i = 0; i < 3; i++ ) less[i] = Take( 3 ) * 8; first = 36; next = Granule; }
		else { for ( int i = 0; i < 3; i++ ) table[i] = Take( 5 ); int a = Take( 4 ) + 1, b = a + Take( 3 ) + 1; first = starts[Math.Min( a, 22 )]; next = starts[Math.Min( b, 22 )]; }
		bool raised = Take( 1 ) == 1; int step = Take( 1 ) == 1 ? 4 : 2; bool even = Take( 1 ) == 1; c.Kind = kind; c.Mixed = mixed && kind == 2; bit = main;

		// scale factors: 21 long bands in four groups, each of which a pair's second can take over from its first; or 12 short ones for each of three windows
		int low = LowerBits[sizes], high = UpperBits[sizes], longs = kind != 2 ? 21 : mixed ? 8 : 0; var scale = c.Scale;
		if ( kind != 2 ) { for ( int i = 0; i < 21; i++ ) if ( (shares & (i < 6 ? 8 : i < 11 ? 4 : i < 16 ? 2 : 1)) == 0 ) scale[i] = Take( i < 11 ? low : high ); }
		else { for ( int i = 0; i < longs; i++ ) scale[i] = Take( low ); }
		Span<int> shorts = stackalloc int[39]; if ( kind == 2 ) for ( int i = mixed ? 9 : 0; i < 36; i++ ) shorts[i] = Take( i < 18 ? low : high );

		// the packed numbers: pairs from up to three tables, then fours of nothing but 0 and 1, to the end of its bits
		var whole = c.Whole; int n = 0;
		for ( int part = 0; part < 3 && n < big; part++ )
		{
			int to = Math.Min( big, part == 0 ? first : part == 1 ? next : Granule ), book = PairsAt[table[part]], more = More[table[part]];
			while ( n < to && bit < end )
			{
				uint now = Look( bits, bit ); int wide = 5, leaf = Pairs[book + (int)(now >> 27)];
				while ( leaf < 0 ) { bit += wide; now = Look( bits, bit ); wide = leaf & 7; leaf = Pairs[book + (int)(now >> (32 - wide)) - (leaf >> 3)]; }
				bit += leaf >> 8; whole[n++] = Number( leaf & 15, more ); whole[n++] = Number( leaf >> 4 & 15, more );
			}
		}
		var fours = even ? FoursEven : Fours;
		while ( n <= Granule - 4 && bit < end )
		{
			uint now = Look( bits, bit ); int leaf = fours[now >> 28]; if ( (leaf & 8) == 0 ) leaf = fours[(leaf >> 3) + (int)(now << 4 >> (32 - (leaf & 3)))]; bit += leaf & 7;
			for ( int i = 0; i < 4; i++ ) whole[n + i] = (leaf & 128 >> i) == 0 ? 0 : Take( 1 ) == 1 ? -1 : 1;
			if ( bit > end ) break; n += 4;   // what goes past the end is none of its own
		}
		if ( bit != end ) Odd++; while ( n > 0 && whole[n - 1] == 0 ) n--; Array.Clear( whole, n, Granule - n );

		var lines = c.Lines; Array.Clear( lines ); int at = 0;
		for ( int b = 0; b < (kind != 2 ? 22 : longs) && at < n; b++ )
		{
			float by = Gain( gain - step * ((b < 21 ? scale[b] : 0) + (raised ? Raised[b] : 0)) ); for ( int stop = starts[b + 1]; at < stop; at++ ) lines[at] = Louder( whole[at] ) * by;
		}
		if ( kind != 2 ) { c.Filled = n; return; }
		// a short band has its three windows one after another: their lines side by side
		int s = mixed ? 3 : 0; for ( ; s < 13 && at < n; s++ ) for ( int w = 0, width = shortStarts[s + 1] - shortStarts[s]; w < 3; w++ )
			{
				float by = Gain( gain - less[w] - step * shorts[s * 3 + w] ); for ( int i = 0; i < width; i++, at++ ) lines[(shortStarts[s] + i) * 3 + w] = Louder( whole[at] ) * by;
			}
		c.Filled = Math.Max( shortStarts[s] * 3, at );
	}

	int Number( int x, int more ) { if ( x == 15 && more > 0 ) x += Take( more ); return x == 0 ? 0 : Take( 1 ) == 1 ? -x : x; }

	static readonly float[] Powers = Row( 8207, x => Math.Pow( x, 4 / 3.0 ) ), Gains = Row( 512, x => Math.Pow( 2, (x - 448) / 4.0 ) );
	static float Louder( int x ) => x < 0 ? -Powers[-x] : Powers[x];
	static float Gain( int quarters ) => Gains[Math.Max( quarters + 448, 0 )];
	static float[] Row( int count, Func<int, double> of ) { var r = new float[count]; for ( int i = 0; i < count; i++ ) r[i] = (float)of( i ); return r; }

	// ---- from lines to samples ----

	static readonly double[] Leaks = [-0.6, -0.535, -0.33, -0.185, -0.095, -0.041, -0.0142, -0.0037];
	static readonly float[] Stay = Row( 8, i => 1 / Math.Sqrt( 1 + Leaks[i] * Leaks[i] ) ), Cross = Row( 8, i => Leaks[i] / Math.Sqrt( 1 + Leaks[i] * Leaks[i] ) );

	/// <summary>What neighbouring bands leak into each other is taken out again, between long blocks.</summary>
	static void Mend( Channel c )
	{
		int bands = c.Kind != 2 ? Math.Min( (c.Filled + 17) / 18, 31 ) : c.Mixed ? 1 : 0; var x = c.Lines;
		for ( int b = 1; b <= bands; b++ ) for ( int i = 0; i < 8; i++ ) { int p = b * 18 - 1 - i, q = b * 18 + i; float low = x[p], high = x[q]; x[p] = low * Stay[i] - high * Cross[i]; x[q] = high * Stay[i] + low * Cross[i]; }
		if ( bands > 0 && c.Filled > 0 ) c.Filled = Math.Max( c.Filled, Math.Min( bands * 18 + 8, Granule ) );
	}

	// 18 lines to 36 moments: the first 9 and the 19th to 27th say the others; 6 lines to 12 in a short block; and how each kind of block swells and fades
	static readonly float[] Long = Row( 18 * 18, n => { int i = n / 18; i = i < 9 ? i : i + 9; return Math.Cos( Math.PI / 72 * (2 * i + 19) * (2 * (n % 18) + 1) ); } );
	static readonly float[] Short = Row( 12 * 6, n => Math.Cos( Math.PI / 24 * (2 * (n / 6) + 7) * (2 * (n % 6) + 1) ) * Math.Sin( Math.PI / 12 * (n / 6 + 0.5) ) );
	static readonly float[][] Swell = [Row( 36, Slow ), Row( 36, i => i < 18 ? Slow( i ) : i < 24 ? 1 : i < 30 ? Fast( i - 18 ) : 0 ), null, Row( 36, i => i < 6 ? 0 : i < 12 ? Fast( i - 6 ) : i < 18 ? 1 : Slow( i ) )];
	static double Slow( int i ) => Math.Sin( Math.PI / 36 * (i + 0.5) );
	static double Fast( int i ) => Math.Sin( Math.PI / 12 * (i + 0.5) );

	/// <summary>Each band's 18 lines become 18 moments of it, which reach over into the next granule's.</summary>
	void Unfold( Channel c )
	{
		float[] x = c.Lines, over = c.Over, to = c.Bands;
		for ( int b = 0, at = 0; b < 32; b++, at += 18 )
		{
			if ( at >= c.Filled ) { for ( int i = 0; i < 18; i++ ) { to[i * 32 + b] = over[at + i]; over[at + i] = 0; } }
			else if ( c.Kind == 2 && !(c.Mixed && b < 2) )
			{
				Array.Clear( raw );
				for ( int w = 0; w < 3; w++ ) for ( int i = 0, k = 0; i < 12; i++, k += 6 ) { int o = at + w; raw[6 + w * 6 + i] += x[o] * Short[k] + x[o + 3] * Short[k + 1] + x[o + 6] * Short[k + 2] + x[o + 9] * Short[k + 3] + x[o + 12] * Short[k + 4] + x[o + 15] * Short[k + 5]; }
				for ( int i = 0; i < 18; i++ ) { to[i * 32 + b] = raw[i] + over[at + i]; over[at + i] = raw[18 + i]; }
			}
			else
			{
				var swell = Swell[c.Kind == 2 ? 0 : c.Kind]; var lines = x.AsSpan( at, 18 );
				for ( int i = 0; i < 18; i++ ) { float s = 0; var turn = Long.AsSpan( i * 18, 18 ); for ( int k = 0; k < lines.Length && k < turn.Length; k++ ) s += lines[k] * turn[k]; if ( i < 9 ) { raw[i] = s; raw[17 - i] = -s; } else raw[9 + i] = raw[44 - i] = s; }
				for ( int i = 0; i < 18; i++ ) { to[i * 32 + b] = raw[i] * swell[i] + over[at + i]; over[at + i] = raw[18 + i] * swell[18 + i]; }
			}
			if ( (b & 1) == 1 ) for ( int i = 1; i < 18; i += 2 ) to[i * 32 + b] = -to[i * 32 + b];   // every other band is the wrong way round
		}
	}

	// the window in the standard's order (its second half mirrors the first), for samples of 16 bits
	static readonly float[] Window = Row( 512, i => { int k = i <= 256 ? i : 512 - i; double v = HalfWindow[k] / 2.0; return i <= 256 || (i / 64 + k / 64) % 2 == 0 ? v : -v; } );
	static readonly float[] Half = Row( 32, i => { int n = 2; while ( n <= i ) n *= 2; int h = n / 2; return i == 0 ? 0 : 0.5 / Math.Cos( Math.PI * (2 * (i - h) + 1) / (2 * n) ); } );

	/// <summary>A moment of the 32 bands becomes 32 samples: turned into 64 numbers, which are heard through a window together with those of the 15 moments before.</summary>
	void Speak( Channel c, int moment, int at )
	{
		var x = c.Bands.AsSpan( moment * 32, 32 ); Cosines( x, half ); var v = c.Voice; c.Turn = c.Turn - 64 & 1023; var mine = v.AsSpan( c.Turn, 64 );
		for ( int i = 0; i < 16; i++ ) { mine[i] = x[16 + i]; mine[48 + i] = -x[i]; mine[32 + i] = -x[16 - i]; } mine[16] = 0; for ( int i = 17; i < 32; i++ ) mine[i] = -x[48 - i];
		var to = sum; Array.Clear( to );
		for ( int p = 0; p < 16; p++ )
		{
			// the lower half of every other moment, the upper of those between
			var from = v.AsSpan( (c.Turn + p * 64 & 1023) + (p & 1) * 32, to.Length ); var window = Window.AsSpan( p * 32, to.Length ); for ( int i = 0; i < to.Length; i++ ) to[i] += from[i] * window[i];
		}
		for ( int i = 0; i < to.Length; i++, at += channels ) { float s = to[i]; row[at] = s >= 32767 ? (short)32767 : s <= -32768 ? (short)-32768 : (short)(s < 0 ? s - 0.5f : s + 0.5f); }
	}

	/// <summary>The sums of 2, 4, 8, 16 or 32 numbers times the cosines of (2k + 1) n pi / 2N, in place: halved until there are two (B. G. Lee's way).</summary>
	static void Cosines( Span<float> x, Span<float> t )
	{
		int n = x.Length, h = n / 2; if ( n == 2 ) { float a = x[0], b = x[1]; x[0] = a + b; x[1] = (a - b) * Root; return; }
		for ( int k = 0; k < h; k++ ) { float a = x[k], b = x[n - 1 - k]; t[k] = a + b; t[h + k] = (a - b) * Half[h + k]; }
		Cosines( t[..h], x[..h] ); Cosines( t[h..], x[h..] );
		for ( int k = 0; k < h - 1; k++ ) { x[2 * k] = t[k]; x[2 * k + 1] = t[h + k] + t[h + k + 1]; } x[n - 2] = t[h - 1]; x[n - 1] = t[n - 1];
	}
}
