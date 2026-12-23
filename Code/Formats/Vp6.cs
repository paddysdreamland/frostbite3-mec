using System;

namespace Frostbite3.Formats;

/// <summary>A picture as a video keeps it: brightness in full, two colour differences at half the size each way, with room around them.</summary>
public sealed class VideoFrame
{
	public const int Border = 64;
	public readonly int Width, Height;
	/// <summary>Brightness, then the two colour planes.</summary>
	public readonly byte[][] Planes = new byte[3][];
	public readonly int[] Stride = new int[3];

	public VideoFrame( int width, int height )
	{
		(Width, Height) = (width, height);
		for ( int p = 0; p < 3; p++ ) { Stride[p] = WidthOf( p ) + 2 * Border; Planes[p] = new byte[Stride[p] * (HeightOf( p ) + 2 * Border)]; }
	}

	public int WidthOf( int plane ) => plane == 0 ? Width : Width / 2;
	public int HeightOf( int plane ) => plane == 0 ? Height : Height / 2;
	public int At( int plane, int x, int y ) => (y + Border) * Stride[plane] + x + Border;

	public void CopyFrom( VideoFrame other ) { for ( int p = 0; p < 3; p++ ) Buffer.BlockCopy( other.Planes[p], 0, Planes[p], 0, Planes[p].Length ); }

	// parts of red, green and blue by brightness and colour, 16 bits of fraction (BT.601, black 16, white 235; half a step of rounding is
	// in the brightness), and the sums cut to a byte where each belongs in the pixel. No calls and no branches a pixel: the editor
	// builds without optimising, where this took as long as the whole decoding.
	static readonly int[] Light = Table( 1.164383f, 16, 32768 ), RedV = Table( 1.596027f, 128 ), GreenU = Table( -0.391762f, 128 ), GreenV = Table( -0.812968f, 128 ), BlueU = Table( 2.017232f, 128 );
	const int Below = 320;
	static readonly uint[] Red = Cut( 0 ), Green = Cut( 8 ), Blue = Cut( 16 );
	static int[] Table( float by, int middle, int more = 0 ) { var t = new int[256]; for ( int i = 0; i < 256; i++ ) t[i] = (int)MathF.Round( (i - middle) * by * 65536 ) + more; return t; }
	static uint[] Cut( int shift ) { var t = new uint[960]; for ( int i = 0; i < t.Length; i++ ) t[i] = (uint)Math.Clamp( i - Below, 0, 255 ) << shift | 0xFF000000; return t; }

	/// <summary>The picture as red, green, blue and full alpha, top row first: the film has its bottom row first.</summary>
	public void ToRgba( uint[] to )
	{
		byte[] light = Planes[0], us = Planes[1], vs = Planes[2]; int[] lightOf = Light, redV = RedV, greenU = GreenU, greenV = GreenV, blueU = BlueU; uint[] red = Red, green = Green, blue = Blue; const int below = Below << 16;
		for ( int y = 0; y < Height; y++ )
		{
			int from = At( 0, 0, y ), u = At( 1, 0, y / 2 ), v = At( 2, 0, y / 2 ), at = (Height - 1 - y) * Width;
			for ( int end = at + Width; at < end; at += 2, from += 2, u++, v++ )
			{
				int cu = us[u], cv = vs[v], r = redV[cv] + below, g = greenU[cu] + greenV[cv] + below, b = blueU[cu] + below, a = lightOf[light[from]];
				to[at] = red[a + r >> 16] | green[a + g >> 16] | blue[a + b >> 16];
				a = lightOf[light[from + 1]];
				to[at + 1] = red[a + r >> 16] | green[a + g >> 16] | blue[a + b >> 16];
			}
		}
	}

	/// <summary>Carry the edges outwards, so that motion may point past them.</summary>
	internal void Extend()
	{
		for ( int p = 0; p < 3; p++ )
		{
			var d = Planes[p]; int w = WidthOf( p ), h = HeightOf( p ), s = Stride[p];
			for ( int y = 0; y < h; y++ ) { int at = At( p, 0, y ); d.AsSpan( at - Border, Border ).Fill( d[at] ); d.AsSpan( at + w, Border ).Fill( d[at + w - 1] ); }
			int first = Border * s, last = (Border + h - 1) * s;
			for ( int y = 0; y < Border; y++ ) { Buffer.BlockCopy( d, first, d, y * s, s ); Buffer.BlockCopy( d, last, d, (Border + h + y) * s, s ); }
		}
	}
}

/// <summary>
/// On2's VP6 as Catalyst's billboards use it: version 6.1, simple profile, two partitions. Written from On2's "VP6 Bitstream and
/// Decoder Specification" 1.02. Where its text and its pseudo-code differ, the streams themselves decided (noted where it matters).
/// Frames have to come in order from a key frame on. Pictures are stored bottom row first.
/// </summary>
public sealed class Vp6Decoder
{
	// ---- the arithmetic decoder

	sealed class Bits
	{
		byte[] data = []; int at, end; ulong value; int have; uint range;

		public void Start( byte[] d, int from, int to ) { (data, at, end, value, have, range) = (d, from, to, 0, 0, 255); Fill(); }

		void Fill() { while ( have <= 56 ) { if ( at < end ) value |= (ulong)data[at] << (56 - have); at++; have += 8; } }

		/// <summary>One decision that is 0 with a chance of probability / 256.</summary>
		public int Bit( int probability )
		{
			uint split = 1 + ((range - 1) * (uint)probability >> 8); ulong mark = (ulong)split << 56; int bit;
			if ( value >= mark ) { value -= mark; range -= split; bit = 1; } else { range = split; bit = 0; }
			if ( range < 128 )
			{
				int shift = System.Numerics.BitOperations.LeadingZeroCount( range ) - 24;
				range <<= shift; value <<= shift; have -= shift; if ( have < 16 ) Fill();
			}
			return bit;
		}

		/// <summary>Bytes taken past the end of the data: more than a few means the reading went wrong.</summary>
		public int Past => at - have / 8 - end;

		public int Flag() => Bit( 128 );
		public int Number( int bits ) { int v = 0; while ( bits-- > 0 ) v = v << 1 | Bit( 128 ); return v; }
		/// <summary>Seven bits for a probability, which is never 0.</summary>
		public byte Chance() { int v = Number( 7 ) << 1; return (byte)(v == 0 ? 1 : v); }
	}

	readonly Bits head = new(), coefficients = new();

	// ---- what stays from frame to frame

	VideoFrame now, last, golden;
	int blocksX, blocksY;              // of 16 x 16
	readonly byte[] modeChance = new byte[60];        // [which neighbours have motion][mode][the last one's mode again, or not]
	readonly byte[] isLong = new byte[2], sign = new byte[2], shortTree = new byte[14], longBits = new byte[16];
	readonly byte[] dcChance = new byte[22], acChance = new byte[2 * 3 * 6 * 11], runChance = new byte[28];
	readonly byte[] band = new byte[64]; readonly int[] scan = new int[64];
	readonly byte[] dcTree = new byte[2 * 3 * 11], modeTree = new byte[3 * 10 * 10];

	// ---- of the frame at hand

	const int None = -1, Intra = 0, Last = 1, Golden = 2;   // what a block is made from
	// modes in the specification's order
	const int NoMotion = 0, IntraMode = 1, NewMotion = 2, Nearest = 3, Near = 4, GoldenStill = 5, GoldenNew = 6, Four = 7, GoldenNearest = 8, GoldenNear = 9;
	static readonly int[] Source = [Last, Intra, Last, Last, Last, Golden, Golden, Last, Golden, Golden];

	sbyte[] source; short[] motionX, motionY; int across;   // of each 16 x 16, with two more around
	int[] aboveDc; sbyte[] aboveSource; bool[] aboveHas; readonly int[] leftDc = new int[4]; readonly sbyte[] leftSource = new sbyte[4]; readonly bool[] leftHas = new bool[4];
	readonly int[] lastDc = new int[9];
	readonly int[] blockX = new int[6], blockY = new int[6]; readonly short[] block = new short[64]; readonly int[] work = new int[64]; readonly byte[] predicted = new byte[64]; readonly int[] soft = new int[72];

	public int Width { get; private set; }
	public int Height { get; private set; }
	/// <summary>How far beyond its end the last frame was read, for checking: about 0 when all is well.</summary>
	public (int Head, int Coefficients) Past => (head.Past, huffman ? plainAt - plainHave / 8 - plainEnd : coefficients.Past);

	/// <summary>Whether a frame stands on its own.</summary>
	public static bool IsKey( ReadOnlySpan<byte> d ) => d.Length > 0 && (d[0] & 0x80) == 0;

	/// <summary>The next picture, valid until the one after. Null when the data is not this kind of VP6 or begins in the middle.</summary>
	public VideoFrame Decode( byte[] d, int from, int size )
	{
		if ( size < 8 || from < 0 || from + size > d.Length ) return null;
		bool key = (d[from] & 0x80) == 0; int quantizer = d[from] >> 1 & 63, at = from + 1, end = from + size;
		if ( (d[from] & 1) == 0 ) return null;                          // one partition: none of the game's
		if ( key )
		{
			if ( d[at] >> 3 is not (6 or 7) || (d[at] >> 1 & 3) != 0 || (d[at] & 1) != 0 ) return null;   // version, profile, interlaced
			at++;
		}
		else if ( last is null ) return null;
		int second = from + (d[at] << 8 | d[at + 1]); at += 2; if ( second >= end ) return null;
		if ( key )
		{
			Size( d[at + 1] * 16, d[at] * 16 ); at += 4;                 // and the size to show it at, which is always the same
			head.Start( d, at, end ); head.Number( 2 );
		}
		else head.Start( d, at, end );
		bool renew = key || head.Flag() != 0;
		huffman = head.Flag() != 0;

		if ( key ) Defaults(); else { ReadModes(); ReadMotion(); }
		ReadCoefficients( key );
		if ( huffman ) { PlainStart( d, second, end ); Trees(); } else coefficients.Start( d, second, end );

		Array.Clear( lastDc ); lastDc[3 + Intra] = lastDc[6 + Intra] = 128;   // colour begins there, not at 0 as the text has it: white came out green
		Array.Clear( aboveHas ); Array.Fill( aboveSource, (sbyte)None ); Array.Fill( source, (sbyte)None );
		int mode = NoMotion, dcStep = DcQuant[quantizer], acStep = AcQuant[quantizer];
		for ( int y = 0; y < blocksY; y++ )
		{
			Array.Clear( leftHas ); Array.Fill( leftSource, (sbyte)None );
			for ( int x = 0; x < blocksX; x++ )
			{
				int here = (y + 2) * across + x + 2;
				if ( key ) { source[here] = Intra; motionX[here] = motionY[here] = 0; } else mode = ReadMode( here, mode );
				Blocks( x, y, source[here], dcStep, acStep );
			}
		}
		now.Extend();
		if ( renew ) golden.CopyFrom( now );
		(last, now) = (now, last);
		return last;
	}

	void Size( int width, int height )
	{
		if ( width == Width && height == Height ) return;
		(Width, Height, blocksX, blocksY) = (width, height, width / 16, height / 16);
		now = new( width, height ); last = new( width, height ); golden = new( width, height );
		across = blocksX + 4; source = new sbyte[across * (blocksY + 2)]; motionX = new short[source.Length]; motionY = new short[source.Length];
		aboveDc = new int[blocksX * 4]; aboveSource = new sbyte[blocksX * 4]; aboveHas = new bool[blocksX * 4];
	}

	// ---- the probabilities

	void Defaults()
	{
		// each pair the other way round than printed: as it stands a still block after a still one would be the least likely of all
		for ( int i = 0; i < 60; i++ ) modeChance[i] = Baseline[i ^ 1];
		 (isLong[0], isLong[1], sign[0], sign[1]) = (162, 164, 128, 128);
		ShortDefault.CopyTo( shortTree, 0 ); SizeDefault.CopyTo( longBits, 0 ); RunDefault.CopyTo( runChance, 0 );
		for ( int i = 1; i < 64; i++ ) band[i] = (byte)Array.FindLastIndex( BandStart, s => s <= i );
		Order();
	}

	static readonly int[] BandStart = [1, 2, 5, 11, 13, 16, 20, 22, 27, 29, 35, 37, 43, 49, 54, 58];

	void Order()
	{
		scan[0] = 0; int n = 1;
		for ( int b = 0; b < 16; b++ ) for ( int i = 1; i < 64; i++ ) if ( band[i] == b ) scan[n++] = ZigZag[i];
	}

	void ReadModes()
	{
		for ( int k = 0; k < 3; k++ )
		{
			if ( head.Bit( 174 ) != 0 ) Array.Copy( ModeVq, (k * 16 + head.Number( 4 )) * 20, modeChance, k * 20, 20 );
			if ( head.Bit( 254 ) == 0 ) continue;
			for ( int i = 0; i < 20; i++ )
			{
				if ( head.Bit( 205 ) == 0 ) continue;
				bool less = head.Bit( 128 ) != 0; int by;
				// read off the figure: the pseudo-code beside it has the first branch the other way round
				if ( head.Bit( 171 ) == 0 ) by = head.Bit( 83 ) == 0 ? 8 : 4;
				else if ( head.Bit( 199 ) != 0 ) by = 4 * head.Number( 7 );
				else by = head.Bit( 140 ) != 0 ? 12 : head.Bit( 125 ) != 0 ? 16 : head.Bit( 104 ) != 0 ? 20 : 24;
				modeChance[k * 20 + i] = (byte)Math.Clamp( modeChance[k * 20 + i] + (less ? -by : by), 0, 255 );
			}
		}
		// a tree for each mode the one before may have had
		Span<int> c = stackalloc int[10];
		for ( int k = 0; k < 3; k++ )
			for ( int i = 0; i < 10; i++ )
			{
				int same = modeChance[k * 20 + i * 2], not = modeChance[k * 20 + i * 2 + 1], total = 0, t = (k * 10 + i) * 10;
				for ( int j = 0; j < 10; j++ ) total += c[j] = j == i ? 0 : 100 * modeChance[k * 20 + j * 2 + 1];
				int still = c[NoMotion] + c[NewMotion], close = c[Nearest] + c[Near], own = c[IntraMode] + c[Four], gold = c[GoldenStill] + c[GoldenNew], goldClose = c[GoldenNearest] + c[GoldenNear];
				modeTree[t + 9] = (byte)(255 - 255 * same / (1 + same + not));
				modeTree[t] = (byte)(1 + 255 * (still + close) / (1 + total));
				modeTree[t + 1] = (byte)(1 + 255 * still / (1 + still + close));
				modeTree[t + 2] = (byte)(1 + 255 * own / (1 + own + gold + goldClose));
				modeTree[t + 3] = (byte)(1 + 255 * c[NoMotion] / (1 + still));
				modeTree[t + 4] = (byte)(1 + 255 * c[Nearest] / (1 + close));
				modeTree[t + 5] = (byte)(1 + 255 * c[IntraMode] / (1 + own));
				modeTree[t + 6] = (byte)(1 + 255 * gold / (1 + gold + goldClose));
				modeTree[t + 7] = (byte)(1 + 255 * c[GoldenStill] / (1 + gold));
				modeTree[t + 8] = (byte)(1 + 255 * c[GoldenNearest] / (1 + goldClose));
			}
	}

	static readonly byte[] LongNew = [237, 231], SignNew = [246, 243];

	void ReadMotion()
	{
		for ( int i = 0; i < 2; i++ ) { if ( head.Bit( LongNew[i] ) != 0 ) isLong[i] = head.Chance(); if ( head.Bit( SignNew[i] ) != 0 ) sign[i] = head.Chance(); }
		for ( int i = 0; i < 14; i++ ) if ( head.Bit( ShortUpdate[i] ) != 0 ) shortTree[i] = head.Chance();
		for ( int i = 0; i < 16; i++ ) if ( head.Bit( LongUpdate[i] ) != 0 ) longBits[i] = head.Chance();
	}

	void ReadCoefficients( bool key )
	{
		// in a key frame a chance that is not given is the last one given for its node, 128 to begin with
		Span<byte> given = stackalloc byte[11]; given.Fill( 128 );
		for ( int i = 0; i < 22; i++ ) if ( head.Bit( DcUpdate[i] ) != 0 ) dcChance[i] = given[i % 11] = head.Chance(); else if ( key ) dcChance[i] = given[i % 11];
		if ( head.Flag() != 0 ) { for ( int i = 1; i < 64; i++ ) if ( head.Bit( BandUpdate[i] ) != 0 ) band[i] = (byte)head.Number( 4 ); Order(); }
		for ( int i = 0; i < 28; i++ ) if ( head.Bit( RunUpdate[i] ) != 0 ) runChance[i] = head.Chance();
		int u = 0;
		for ( int before = 0; before < 3; before++ ) for ( int plane = 0; plane < 2; plane++ ) for ( int b = 0; b < 6; b++ )
		{
			int t = ((plane * 3 + before) * 6 + b) * 11;
			for ( int i = 0; i < 11; i++, u++ ) if ( head.Bit( AcUpdate[u] ) != 0 ) acChance[t + i] = given[i] = head.Chance(); else if ( key ) acChance[t + i] = given[i];
		}
		for ( int plane = 0; plane < 2; plane++ ) for ( int near = 0; near < 3; near++ ) for ( int i = 0; i < 11; i++ )
		{
			int p = dcChance[plane * 11 + i]; if ( i < 5 ) p = Math.Clamp( (p * DcEqs[i * 6 + near * 2] + 128 >> 8) + DcEqs[i * 6 + near * 2 + 1], 1, 255 );
			dcTree[(plane * 3 + near) * 11 + i] = (byte)p;
		}
	}

	// ---- a 16 x 16: how it is made

	int[] near; int nearFor;
	int nearestX, nearestY, nearX, nearY, nearestAt, nearCount;

	/// <summary>The motion of the neighbours made from the same picture: the first that moves, and the first that moves differently.</summary>
	void Neighbours( int here, int from )
	{
		if ( nearFor != across ) { near = [-across, -1, -across - 1, -across + 1, -2 * across, -2, -across - 2, -2 * across - 1, -2 * across + 1, -across + 2, -2 * across - 2, -2 * across + 2]; nearFor = across; }
		(nearestX, nearestY, nearX, nearY, nearestAt, nearCount) = (0, 0, 0, 0, 12, 0);
		for ( int i = 0; i < 12; i++ )
		{
			int n = here + near[i]; if ( source[n] != from ) continue;
			int x = motionX[n], y = motionY[n]; if ( x == 0 && y == 0 ) continue;
			if ( nearCount == 0 ) { (nearestX, nearestY, nearestAt, nearCount) = (x, y, i, 1); continue; }
			if ( x == nearestX && y == nearestY ) continue;
			(nearX, nearY, nearCount) = (x, y, 2); return;
		}
	}

	int ReadMode( int here, int before )
	{
		Neighbours( here, Last );
		// both, neither, only the nearest: the document has the last two the other way round, but its rows give copying 0 in the second
		int t = ((nearCount + 1) % 3 * 10 + before) * 10, mode;
		if ( head.Bit( modeTree[t + 9] ) != 0 ) mode = before;
		else if ( head.Bit( modeTree[t] ) == 0 )
			mode = head.Bit( modeTree[t + 1] ) == 0 ? head.Bit( modeTree[t + 3] ) == 0 ? NoMotion : NewMotion : head.Bit( modeTree[t + 4] ) == 0 ? Nearest : Near;
		else if ( head.Bit( modeTree[t + 2] ) == 0 ) mode = head.Bit( modeTree[t + 5] ) == 0 ? IntraMode : Four;
		else mode = head.Bit( modeTree[t + 6] ) == 0 ? head.Bit( modeTree[t + 7] ) == 0 ? GoldenStill : GoldenNew : head.Bit( modeTree[t + 8] ) == 0 ? GoldenNearest : GoldenNear;

		int x = 0, y = 0;
		if ( mode is GoldenNew or GoldenNearest or GoldenNear ) Neighbours( here, Golden );
		switch ( mode )
		{
			case Nearest or GoldenNearest: (x, y) = (nearestX, nearestY); break;
			case Near or GoldenNear: (x, y) = (nearX, nearY); break;
			case NewMotion or GoldenNew: (x, y) = NewVector(); break;
			case Four:
				Span<int> kind = stackalloc int[4]; int sumX = 0, sumY = 0;
				for ( int b = 0; b < 4; b++ ) kind[b] = head.Number( 2 );
				for ( int b = 0; b < 4; b++ ) { (x, y) = kind[b] switch { 0 => (0, 0), 1 => NewVector(), 2 => (nearestX, nearestY), _ => (nearX, nearY) }; blockX[b] = x; blockY[b] = y; sumX += x; sumY += y; }
				blockX[4] = blockX[5] = sumX / 4; blockY[4] = blockY[5] = sumY / 4;
				break;
		}
		if ( mode != Four ) for ( int b = 0; b < 6; b++ ) { blockX[b] = x; blockY[b] = y; }
		source[here] = (sbyte)Source[mode]; motionX[here] = (short)x; motionY[here] = (short)y;   // of four, the last speaks for all
		return mode;
	}

	/// <summary>Motion given as it differs from the nearest, if that is right above or to the left.</summary>
	(int, int) NewVector()
	{
		int x = Component( 0 ), y = Component( 1 );
		return nearestAt < 2 ? (x + nearestX, y + nearestY) : (x, y);
	}

	int Component( int i )
	{
		int v, s = i * 7, l = i * 8;
		// 1 is the long form, whatever the table calls it; and nothing has no sign
		if ( head.Bit( isLong[i] ) != 0 )
		{
			v = head.Bit( longBits[l] ) | head.Bit( longBits[l + 1] ) << 1 | head.Bit( longBits[l + 2] ) << 2;
			v |= head.Bit( longBits[l + 7] ) << 7; v |= head.Bit( longBits[l + 6] ) << 6; v |= head.Bit( longBits[l + 5] ) << 5; v |= head.Bit( longBits[l + 4] ) << 4;
			v |= (v & 0xF0) != 0 ? head.Bit( longBits[l + 3] ) << 3 : 8;
		}
		else if ( head.Bit( shortTree[s] ) != 0 ) v = head.Bit( shortTree[s + 4] ) != 0 ? 6 + head.Bit( shortTree[s + 6] ) : 4 + head.Bit( shortTree[s + 5] );
		else v = head.Bit( shortTree[s + 1] ) != 0 ? 2 + head.Bit( shortTree[s + 3] ) : head.Bit( shortTree[s + 2] );
		return v != 0 && head.Bit( sign[i] ) != 0 ? -v : v;
	}

	// ---- its six blocks of 8 x 8

	void Blocks( int mx, int my, int from, int dcStep, int acStep )
	{
		for ( int b = 0; b < 6; b++ )
		{
			int plane = b < 4 ? 0 : b - 3, above = mx * 4 + (b < 4 ? b & 1 : b - 2), left = b < 4 ? b >> 1 : b - 2;
			int end = huffman ? ReadPlain( plane == 0 ? 0 : 1, acStep ) : ReadBlock( plane == 0 ? 0 : 1, (leftHas[left] ? 1 : 0) + (aboveHas[above] ? 1 : 0), acStep );
			leftHas[left] = aboveHas[above] = block[0] != 0;

			// the mean is given as it differs from the neighbours' made the same way
			int dc = block[0], count = 0, guess = 0;
			if ( leftSource[left] == from ) { guess += leftDc[left]; count++; }
			if ( aboveSource[above] == from ) { guess += aboveDc[above]; count++; }
			dc += count == 0 ? lastDc[plane * 3 + from] : count == 2 ? guess / 2 : guess;
			lastDc[plane * 3 + from] = leftDc[left] = aboveDc[above] = dc; leftSource[left] = aboveSource[above] = (sbyte)from;

			int x = plane == 0 ? mx * 16 + (b & 1) * 8 : mx * 8, y = plane == 0 ? my * 16 + (b >> 1) * 8 : my * 8;
			var to = now.Planes[plane]; int at = now.At( plane, x, y ), stride = now.Stride[plane];
			ReadOnlySpan<byte> under; int underStride;
			if ( from == Intra ) { predicted.AsSpan().Fill( 128 ); under = predicted; underStride = 8; }
			else
			{
				var old = from == Last ? last : golden; int shift = plane == 0 ? 2 : 3, vx = blockX[b], vy = blockY[b];
				int px = Math.Clamp( x + (vx >> shift), -VideoFrame.Border + 2, old.WidthOf( plane ) + VideoFrame.Border - 11 ), py = Math.Clamp( y + (vy >> shift), -VideoFrame.Border + 2, old.HeightOf( plane ) + VideoFrame.Border - 11 );
				int fx = plane == 0 ? (vx & 3) * 2 : vx & 7, fy = plane == 0 ? (vy & 3) * 2 : vy & 7; underStride = old.Stride[plane];
				var pixels = old.Planes[plane].AsSpan( old.At( plane, px, py ) );
				if ( fx == 0 && fy == 0 ) under = pixels; else { Between( pixels, underStride, fx * 16, fy * 16 ); under = predicted; underStride = 8; }
			}
			block[0] = (short)(dc * dcStep);
			if ( end == 0 ) Flat( under, underStride, to, at, stride, block[0] + 15 >> 5 ); else { Transform(); Add( under, underStride, to, at, stride ); }
		}
	}

	/// <summary>A picture's values between its points, from the two on either side, first across and then down.</summary>
	void Between( ReadOnlySpan<byte> s, int stride, int fx, int fy )
	{
		int rows = fy == 0 ? 8 : 9, a = 128 - fx;
		for ( int y = 0; y < rows; y++ )
		{
			var line = s.Slice( y * stride, 9 ); var into = soft.AsSpan( y * 8, 8 );
			if ( fx == 0 ) for ( int x = 0; x < 8; x++ ) into[x] = line[x];
			else for ( int x = 0; x < 8; x++ ) into[x] = line[x] * a + line[x + 1] * fx + 64 >> 7;
		}
		if ( fy == 0 ) { for ( int i = 0; i < 64; i++ ) predicted[i] = (byte)soft[i]; return; }
		a = 128 - fy; for ( int i = 0; i < 64; i++ ) predicted[i] = (byte)(soft[i] * a + soft[i + 8] * fy + 64 >> 7);
	}

	static void Flat( ReadOnlySpan<byte> under, int underStride, byte[] to, int at, int stride, int by )
	{
		for ( int y = 0; y < 8; y++ )
		{
			var a = under.Slice( y * underStride, 8 ); var b = to.AsSpan( at + y * stride, 8 );
			if ( by == 0 ) a.CopyTo( b ); else for ( int x = 0; x < 8; x++ ) b[x] = Byte( a[x] + by );
		}
	}

	void Add( ReadOnlySpan<byte> under, int underStride, byte[] to, int at, int stride )
	{
		for ( int y = 0; y < 8; y++ )
		{
			var a = under.Slice( y * underStride, 8 ); var b = to.AsSpan( at + y * stride, 8 ); var w = work.AsSpan( y * 8, 8 );
			for ( int x = 0; x < 8; x++ ) b[x] = Byte( a[x] + w[x] );
		}
	}

	static byte Byte( int v ) => (uint)v < 256 ? (byte)v : v < 0 ? (byte)0 : (byte)255;

	// ---- the numbers of a block

	static readonly int[] Least = [5, 7, 11, 19, 35, 67];
	static readonly byte[][] Extra = [[159], [165, 145], [173, 148, 140], [176, 155, 140, 135], [180, 157, 141, 134, 130], [254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129]];   // the 130 is missing in the document; VP8 has the same table (RFC 6386)
	static readonly byte[] AcBand = [0, 0, 1, 1, 1, 2, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5];

	/// <summary>Into block, in picture order; the mean as given, the others at their full size. The place of the last one that is not 0.</summary>
	int ReadBlock( int plane, int around, int step )
	{
		Array.Clear( block ); var bits = coefficients; int at = 0, end = 0, before = 0; var tree = dcTree.AsSpan( (plane * 3 + around) * 11, 11 ); bool first = true;
		while ( true )
		{
			int run = 1;
			if ( (at > 1 && before == 0) || bits.Bit( tree[0] ) != 0 )
			{
				int v;
				if ( bits.Bit( tree[2] ) == 0 ) { v = 1; before = 1; }
				else
				{
					before = 2;
					if ( bits.Bit( tree[3] ) == 0 ) v = bits.Bit( tree[4] ) == 0 ? 2 : 3 + bits.Bit( tree[5] );
					else
					{
						int kind = bits.Bit( tree[6] ) == 0 ? bits.Bit( tree[7] ) : bits.Bit( tree[8] ) == 0 ? 2 + bits.Bit( tree[9] ) : 4 + bits.Bit( tree[10] );
						v = 0; foreach ( var p in Extra[kind] ) v = v << 1 | bits.Bit( p );
						v += Least[kind];
					}
				}
				if ( bits.Flag() != 0 ) v = -v;
				if ( first ) block[0] = (short)v; else { block[scan[at]] = (short)(v * step); end = at; }
			}
			else
			{
				before = 0;
				if ( !first )
				{
					if ( bits.Bit( tree[1] ) == 0 ) break;
					var r = runChance.AsSpan( at >= 6 ? 14 : 0, 14 );
					if ( bits.Bit( r[0] ) == 0 ) run = bits.Bit( r[1] ) == 0 ? 1 + bits.Bit( r[2] ) : 3 + bits.Bit( r[3] );
					else if ( bits.Bit( r[4] ) == 0 ) run = bits.Bit( r[5] ) == 0 ? 5 + bits.Bit( r[6] ) : 7 + bits.Bit( r[7] );
					else { run = 9; for ( int i = 0; i < 6; i++ ) run += bits.Bit( r[8 + i] ) << i; }
				}
			}
			first = false; at += run; if ( at >= 64 ) break;
			tree = acChance.AsSpan( ((plane * 3 + before) * 6 + AcBand[at]) * 11, 11 );
		}
		return end;
	}

	// ---- the same numbers in Huffman codes, which most frames use

	bool huffman; byte[] plain = []; int plainAt, plainEnd; ulong plainBits; int plainHave;
	readonly int[] dcRun = new int[2], acRun = new int[2];      // blocks still to come with no mean, with nothing but a mean
	readonly Codes[] dcCodes = [new( 12 ), new( 12 )], runCodes = [new( 9 ), new( 9 )], acCodes = new Codes[2 * 3 * 4];

	void PlainStart( byte[] d, int from, int end ) { (plain, plainAt, plainEnd, plainBits, plainHave) = (d, from, end, 0, 0); Array.Clear( dcRun ); Array.Clear( acRun ); }

	void More() { while ( plainHave <= 56 ) { if ( plainAt < plainEnd ) plainBits |= (ulong)plain[plainAt] << (56 - plainHave); plainAt++; plainHave += 8; } }

	int Plain( int bits ) { if ( bits == 0 ) return 0; if ( plainHave < bits ) More(); int v = (int)(plainBits >> (64 - bits)); plainBits <<= bits; plainHave -= bits; return v; }

	/// <summary>A code for each of a few symbols, the shorter the likelier, built from their weights as the specification says to.</summary>
	sealed class Codes( int symbols )
	{
		const int Quick = 9;
		readonly int[] symbol = new int[symbols * 2], weight = new int[symbols * 2], left = new int[symbols * 2], right = new int[symbols * 2];
		readonly short[] table = new short[1 << Quick];        // symbol and length, or the node where nine bits have led

		public void Build( ReadOnlySpan<int> weights )
		{
			// of two that weigh the same the later symbol comes first, and nothing weighs 0: the document says neither, but only so is a
			// frame used up to its last byte
			int n = symbols; for ( int i = 0; i < n; i++ ) { int s = n - 1 - i; symbol[i] = s; weight[i] = weights[s]; left[i] = right[i] = -1; }
			Sort( 0, n );
			for ( int i = 0; i < n - 1; i++ )
			{
				int a = 2 * i; (symbol[n + i], weight[n + i], left[n + i], right[n + i]) = (-1, weight[a] + weight[a + 1], a, a + 1);
				// in before the first that weighs as much
				int at = n + i; while ( at > a + 2 && weight[at - 1] >= weight[at] ) { Swap( at, at - 1 ); at--; }
			}
			for ( int v = 0; v < table.Length; v++ )
			{
				int node = 2 * n - 2, used = 0; while ( symbol[node] < 0 && used < Quick ) node = (v >> (Quick - 1 - used++) & 1) == 0 ? left[node] : right[node];
				table[v] = (short)(symbol[node] >= 0 ? symbol[node] << 4 | used : -1 - node);
			}
		}

		// in order of weight, equals as they were; children are always before their parents, so moving a parent is safe
		void Sort( int from, int to ) { for ( int i = from + 1; i < to; i++ ) for ( int j = i; j > from && weight[j - 1] > weight[j]; j-- ) Swap( j, j - 1 ); }
		void Swap( int a, int b ) { (symbol[a], symbol[b]) = (symbol[b], symbol[a]); (weight[a], weight[b]) = (weight[b], weight[a]); (left[a], left[b]) = (left[b], left[a]); (right[a], right[b]) = (right[b], right[a]); }

		public int Read( Vp6Decoder d )
		{
			if ( d.plainHave < 32 ) d.More();
			int e = table[d.plainBits >> (64 - Quick)]; if ( e >= 0 ) { int n = e & 15; d.plainBits <<= n; d.plainHave -= n; return e >> 4; }
			d.plainBits <<= Quick; d.plainHave -= Quick; int node = -1 - e; while ( symbol[node] < 0 ) node = d.Plain( 1 ) == 0 ? left[node] : right[node];
			return symbol[node];
		}
	}

	void Trees()
	{
		Span<int> w = stackalloc int[12];
		// what goes either way at a branch, and never nothing
		static (int, int) Split( int weight, int p ) => (Math.Max( 1, weight * p >> 8 ), Math.Max( 1, weight * (255 - p) >> 8 ));
		static void Tokens( ReadOnlySpan<byte> p, Span<int> w )
		{
			var (nothing, rest) = Split( 256, p[0] ); (w[11], w[0]) = Split( nothing, p[1] );
			(w[1], rest) = Split( rest, p[2] ); (int low, rest) = Split( rest, p[3] ); (w[2], low) = Split( low, p[4] ); (w[3], w[4]) = Split( low, p[5] );
			(low, rest) = Split( rest, p[6] ); (w[5], w[6]) = Split( low, p[7] ); (low, rest) = Split( rest, p[8] ); (w[7], w[8]) = Split( low, p[9] ); (w[9], w[10]) = Split( rest, p[10] );
		}
		for ( int plane = 0; plane < 2; plane++ )
		{
			Tokens( dcChance.AsSpan( plane * 11, 11 ), w ); dcCodes[plane].Build( w );
			for ( int before = 0; before < 3; before++ ) for ( int b = 0; b < 4; b++ ) { Tokens( acChance.AsSpan( ((plane * 3 + before) * 6 + b) * 11, 11 ), w ); (acCodes[(plane * 3 + before) * 4 + b] ??= new( 12 )).Build( w ); }
			var p = runChance.AsSpan( plane * 14, 14 );           // here it is where in the block a run begins, not the plane
			var (near, far) = Split( 256, p[0] ); var (x, y) = Split( near, p[1] ); (w[0], w[1]) = Split( x, p[2] ); (w[2], w[3]) = Split( y, p[3] );
			(far, w[8]) = Split( far, p[4] ); (x, y) = Split( far, p[5] ); (w[4], w[5]) = Split( x, p[6] ); (w[6], w[7]) = Split( y, p[7] );
			runCodes[plane].Build( w[..9] );
		}
	}

	/// <summary>How many more blocks have nothing here either.</summary>
	int BlockRun()
	{
		int run = 1 + Plain( 2 );
		if ( run == 3 ) return run + Plain( 2 );
		if ( run == 4 ) return Plain( 1 ) != 0 ? 11 + Plain( 6 ) : 7 + Plain( 2 );
		return run;
	}

	int PlainValue( int token )
	{
		int v = token <= 4 ? token : token < 10 ? Least[token - 5] + Plain( token - 4 ) : 67 + Plain( 11 );
		return Plain( 1 ) != 0 ? -v : v;
	}

	int ReadPlain( int plane, int step )
	{
		Array.Clear( block ); int end = 0, before = 0;
		if ( dcRun[plane] > 0 ) dcRun[plane]--;
		else
		{
			int token = dcCodes[plane].Read( this );
			if ( token == 0 ) dcRun[plane] = BlockRun() - 1;
			else if ( token < 11 ) { int v = PlainValue( token ); block[0] = (short)v; before = v is 1 or -1 ? 1 : 2; }
		}
		if ( acRun[plane] > 0 ) { acRun[plane]--; return 0; }
		for ( int at = 1; at < 64; )
		{
			int token = acCodes[(plane * 3 + before) * 4 + Math.Min( (int)AcBand[at], 3 )].Read( this );
			if ( token == 11 ) { if ( at == 1 ) acRun[plane] = BlockRun() - 1; break; }
			if ( token == 0 ) { int run = runCodes[at >= 6 ? 1 : 0].Read( this ); at += run < 8 ? run + 1 : 9 + Plain( 6 ); before = 0; continue; }
			int v = PlainValue( token ); block[scan[at]] = (short)(v * step); end = at; before = v is 1 or -1 ? 1 : 2; at++;
		}
		return end;
	}

	// ---- back from frequencies to points

	static int M( int c, int v ) => c * v >> 16;

	void Transform()
	{
		const int C1 = 64277, C2 = 60547, C3 = 54491, C4 = 46341, C5 = 36410, C6 = 25080, C7 = 12785;
		var ip = block; var w = work;
		for ( int i = 0; i < 64; i += 8 )
		{
			int a0 = ip[i], a1 = ip[i + 1], a2 = ip[i + 2], a3 = ip[i + 3], a4 = ip[i + 4], a5 = ip[i + 5], a6 = ip[i + 6], a7 = ip[i + 7];
			if ( (a1 | a2 | a3 | a4 | a5 | a6 | a7) == 0 ) { int f = M( C4, a0 ); w[i] = w[i + 1] = w[i + 2] = w[i + 3] = w[i + 4] = w[i + 5] = w[i + 6] = w[i + 7] = f; continue; }
			int A = M( C1, a1 ) + M( C7, a7 ), B = M( C7, a1 ) - M( C1, a7 ), C = M( C3, a3 ) + M( C5, a5 ), D = M( C3, a5 ) - M( C5, a3 );
			int Ad = M( C4, A - C ), Bd = M( C4, B - D ), Cd = A + C, Dd = B + D, E = M( C4, a0 + a4 ), F = M( C4, a0 - a4 ), G = M( C2, a2 ) + M( C6, a6 ), H = M( C6, a2 ) - M( C2, a6 );
			int Ed = E - G, Gd = E + G, Add = F + Ad, Bdd = Bd - H, Fd = F - Ad, Hd = Bd + H;
			w[i] = Gd + Cd; w[i + 7] = Gd - Cd; w[i + 1] = Add + Hd; w[i + 2] = Add - Hd; w[i + 3] = Ed + Dd; w[i + 4] = Ed - Dd; w[i + 5] = Fd + Bdd; w[i + 6] = Fd - Bdd;
		}
		for ( int i = 0; i < 8; i++ )
		{
			int a1 = w[i + 8], a2 = w[i + 16], a3 = w[i + 24], a5 = w[i + 40], a6 = w[i + 48], a7 = w[i + 56];
			int A = M( C1, a1 ) + M( C7, a7 ), B = M( C7, a1 ) - M( C1, a7 ), C = M( C3, a3 ) + M( C5, a5 ), D = M( C3, a5 ) - M( C5, a3 );
			// rounded to the nearest by the 8, which the pseudo-code leaves out
			int Ad = M( C4, A - C ), Bd = M( C4, B - D ), Cd = A + C, Dd = B + D, E = M( C4, w[i] + w[i + 32] ) + 8, F = M( C4, w[i] - w[i + 32] ) + 8, G = M( C2, a2 ) + M( C6, a6 ), H = M( C6, a2 ) - M( C2, a6 );
			int Ed = E - G, Gd = E + G, Add = F + Ad, Bdd = Bd - H, Fd = F - Ad, Hd = Bd + H;
			w[i] = Gd + Cd >> 4; w[i + 56] = Gd - Cd >> 4; w[i + 8] = Add + Hd >> 4; w[i + 16] = Add - Hd >> 4; w[i + 24] = Ed + Dd >> 4; w[i + 32] = Ed - Dd >> 4; w[i + 40] = Fd + Bdd >> 4; w[i + 48] = Fd - Bdd >> 4;
		}
	}

	// ---- the specification's tables

	static readonly byte[] ModeVq =
	[
		9, 15, 32, 25, 7, 19, 9, 21, 1, 12, 14, 12, 3, 18, 14, 23, 3, 10, 0, 4,
		48, 39, 1, 2, 11, 27, 29, 44, 7, 27, 1, 4, 0, 3, 1, 6, 1, 2, 0, 0,
		21, 32, 1, 2, 4, 10, 32, 43, 6, 23, 2, 3, 1, 19, 1, 6, 12, 21, 0, 7,
		69, 83, 0, 0, 0, 2, 10, 29, 3, 12, 0, 1, 0, 3, 0, 3, 2, 2, 0, 0,
		11, 20, 1, 4, 18, 36, 43, 48, 13, 35, 0, 2, 0, 5, 3, 12, 1, 2, 0, 0,
		70, 44, 0, 1, 2, 10, 37, 46, 8, 26, 0, 2, 0, 2, 0, 2, 0, 1, 0, 0,
		8, 15, 0, 1, 8, 21, 74, 53, 22, 42, 0, 1, 0, 2, 0, 3, 1, 2, 0, 0,
		141, 42, 0, 0, 1, 4, 11, 24, 1, 11, 0, 1, 0, 1, 0, 2, 0, 0, 0, 0,
		8, 19, 4, 10, 24, 45, 21, 37, 9, 29, 0, 3, 1, 7, 11, 25, 0, 2, 0, 1,
		46, 42, 0, 1, 2, 10, 54, 51, 10, 30, 0, 2, 0, 2, 0, 1, 0, 1, 0, 0,
		28, 32, 0, 0, 3, 10, 75, 51, 14, 33, 0, 1, 0, 2, 0, 1, 1, 2, 0, 0,
		100, 46, 0, 1, 3, 9, 21, 37, 5, 20, 0, 1, 0, 2, 1, 2, 0, 1, 0, 0,
		27, 29, 0, 1, 9, 25, 53, 51, 12, 34, 0, 1, 0, 3, 1, 5, 0, 2, 0, 0,
		80, 38, 0, 0, 1, 4, 69, 33, 5, 16, 0, 1, 0, 1, 0, 0, 0, 1, 0, 0,
		16, 20, 0, 0, 2, 8, 104, 49, 15, 33, 0, 1, 0, 1, 0, 1, 1, 1, 0, 0,
		194, 16, 0, 0, 1, 1, 1, 9, 1, 3, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0,
		41, 22, 1, 0, 1, 31, 0, 0, 0, 0, 0, 1, 1, 7, 0, 1, 98, 25, 4, 10,
		123, 37, 6, 4, 1, 27, 0, 0, 0, 0, 5, 8, 1, 7, 0, 1, 12, 10, 0, 2,
		26, 14, 14, 12, 0, 24, 0, 0, 0, 0, 55, 17, 1, 9, 0, 36, 5, 7, 1, 3,
		209, 5, 0, 0, 0, 27, 0, 0, 0, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 0,
		2, 5, 4, 5, 0, 121, 0, 0, 0, 0, 0, 3, 2, 4, 1, 4, 2, 2, 0, 1,
		175, 5, 0, 1, 0, 48, 0, 0, 0, 0, 0, 2, 0, 1, 0, 2, 0, 1, 0, 0,
		83, 5, 2, 3, 0, 102, 0, 0, 0, 0, 1, 3, 0, 2, 0, 1, 0, 0, 0, 0,
		233, 6, 0, 0, 0, 8, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 1, 0, 0,
		34, 16, 112, 21, 1, 28, 0, 0, 0, 0, 6, 8, 1, 7, 0, 3, 2, 5, 0, 2,
		159, 35, 2, 2, 0, 25, 0, 0, 0, 0, 3, 6, 0, 5, 0, 1, 4, 4, 0, 1,
		75, 39, 5, 7, 2, 48, 0, 0, 0, 0, 3, 11, 2, 16, 1, 4, 7, 10, 0, 2,
		212, 21, 0, 1, 0, 9, 0, 0, 0, 0, 1, 2, 0, 2, 0, 0, 2, 2, 0, 0,
		4, 2, 0, 0, 0, 172, 0, 0, 0, 0, 0, 1, 0, 2, 0, 0, 2, 0, 0, 0,
		187, 22, 1, 1, 0, 17, 0, 0, 0, 0, 3, 6, 0, 4, 0, 1, 4, 4, 0, 1,
		133, 6, 1, 2, 1, 70, 0, 0, 0, 0, 0, 2, 0, 4, 0, 3, 1, 1, 0, 0,
		251, 1, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
		2, 3, 2, 3, 0, 2, 0, 2, 0, 0, 11, 4, 1, 4, 0, 2, 3, 2, 0, 4,
		49, 46, 3, 4, 7, 31, 42, 41, 0, 0, 2, 6, 1, 7, 1, 4, 2, 4, 0, 1,
		26, 25, 1, 1, 2, 10, 67, 39, 0, 0, 1, 1, 0, 14, 0, 2, 31, 26, 1, 6,
		103, 46, 1, 2, 2, 10, 33, 42, 0, 0, 1, 4, 0, 3, 0, 1, 1, 3, 0, 0,
		14, 31, 9, 13, 14, 54, 22, 29, 0, 0, 2, 6, 4, 18, 6, 13, 1, 5, 0, 1,
		85, 39, 0, 0, 1, 9, 69, 40, 0, 0, 0, 1, 0, 3, 0, 1, 2, 3, 0, 0,
		31, 28, 0, 0, 3, 14, 130, 34, 0, 0, 0, 1, 0, 3, 0, 1, 3, 3, 0, 1,
		171, 25, 0, 0, 1, 5, 25, 21, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0,
		17, 21, 68, 29, 6, 15, 13, 22, 0, 0, 6, 12, 3, 14, 4, 10, 1, 7, 0, 3,
		51, 39, 0, 1, 2, 12, 91, 44, 0, 0, 0, 2, 0, 3, 0, 1, 2, 3, 0, 1,
		81, 25, 0, 0, 2, 9, 106, 26, 0, 0, 0, 1, 0, 1, 0, 1, 1, 1, 0, 0,
		140, 37, 0, 1, 1, 8, 24, 33, 0, 0, 1, 2, 0, 2, 0, 1, 1, 2, 0, 0,
		14, 23, 1, 3, 11, 53, 90, 31, 0, 0, 0, 3, 1, 5, 2, 6, 1, 2, 0, 0,
		123, 29, 0, 0, 1, 7, 57, 30, 0, 0, 0, 1, 0, 1, 0, 1, 0, 1, 0, 0,
		13, 14, 0, 0, 4, 20, 175, 20, 0, 0, 0, 1, 0, 1, 0, 1, 1, 1, 0, 0,
		202, 23, 0, 0, 1, 3, 2, 9, 0, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 0,
	];
	static readonly byte[] Baseline =
	[
		42, 69, 2, 1, 7, 1, 42, 44, 22, 6, 3, 1, 2, 0, 5, 1, 1, 0, 0, 0,
		8, 229, 1, 1, 8, 0, 0, 0, 0, 0, 2, 1, 1, 0, 0, 0, 1, 1, 0, 0,
		35, 122, 1, 1, 6, 1, 34, 46, 0, 0, 2, 1, 1, 0, 1, 0, 1, 1, 0, 0,
	];
	static readonly short[] DcEqs =
	[
		122, 133, 133, 51, 142, -16,
		0, 1, 0, 1, 0, 1,
		78, 171, 169, 71, 221, -30,
		139, 117, 214, 44, 246, -3,
		168, 79, 210, 38, 203, 17,
	];
	static readonly byte[] BandUpdate =
	[
		0, 132, 132, 159, 153, 151, 161, 170, 164, 162, 136, 110, 103, 114, 129, 118,
		124, 125, 132, 136, 114, 110, 142, 135, 134, 123, 143, 126, 153, 183, 166, 161,
		171, 180, 179, 164, 203, 218, 225, 217, 215, 206, 203, 217, 229, 241, 248, 243,
		253, 255, 253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
	];
	static readonly byte[] DcQuant =
	[
		188, 188, 188, 188, 180, 172, 172, 172, 172, 172, 168, 164, 164, 160, 160, 160,
		160, 140, 140, 140, 140, 132, 132, 132, 132, 128, 128, 128, 108, 108, 104, 104,
		100, 100, 96, 96, 92, 92, 76, 76, 76, 76, 72, 72, 68, 64, 64, 64,
		64, 64, 60, 44, 44, 44, 40, 40, 36, 32, 28, 20, 12, 12, 8, 8,
	];
	static readonly short[] AcQuant =
	[
		376, 368, 360, 352, 344, 328, 312, 296, 280, 264, 248, 232, 216, 212, 208, 204,
		200, 196, 192, 188, 184, 180, 176, 172, 168, 160, 156, 148, 144, 140, 136, 132,
		128, 124, 120, 116, 112, 108, 104, 100, 96, 92, 88, 84, 80, 76, 72, 68,
		64, 60, 56, 52, 48, 44, 40, 36, 32, 28, 24, 20, 16, 12, 8, 4,
	];
	static readonly byte[] LongUpdate =
	[
		254, 254, 254, 254, 254, 250, 250, 252, 254, 254, 254, 254, 254, 251, 251, 254,
	];
	static readonly byte[] DcUpdate =
	[
		146, 255, 181, 207, 232, 243, 238, 251, 244, 250, 249,
		179, 255, 214, 240, 250, 255, 244, 255, 255, 255, 255,
	];
	static readonly byte[] AcUpdate =
	[
		227, 246, 230, 247, 244, 255, 255, 255, 255, 255, 255,
		255, 255, 209, 231, 231, 249, 249, 253, 255, 255, 255,
		255, 255, 225, 242, 241, 251, 253, 255, 255, 255, 255,
		255, 255, 241, 253, 252, 255, 255, 255, 255, 255, 255,
		255, 255, 248, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		240, 255, 248, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 240, 253, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		206, 203, 227, 239, 247, 255, 253, 255, 255, 255, 255,
		207, 199, 220, 236, 243, 252, 252, 255, 255, 255, 255,
		212, 219, 230, 243, 244, 253, 252, 255, 255, 255, 255,
		236, 237, 247, 252, 253, 255, 255, 255, 255, 255, 255,
		240, 240, 248, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		230, 233, 249, 255, 255, 255, 255, 255, 255, 255, 255,
		238, 238, 250, 255, 255, 255, 255, 255, 255, 255, 255,
		248, 251, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		225, 239, 227, 231, 244, 253, 243, 255, 255, 253, 255,
		232, 234, 224, 228, 242, 249, 242, 252, 251, 251, 255,
		235, 249, 238, 240, 251, 255, 249, 255, 253, 253, 255,
		249, 253, 251, 250, 255, 255, 255, 255, 255, 255, 255,
		251, 250, 249, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		243, 244, 250, 250, 255, 255, 255, 255, 255, 255, 255,
		249, 248, 250, 253, 255, 255, 255, 255, 255, 255, 255,
		253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
		255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
	];
	static readonly byte[] RunUpdate =
	[
		219, 246, 238, 249, 232, 239, 249, 255, 248, 253, 239, 244, 241, 248,
		198, 232, 251, 253, 219, 241, 253, 255, 248, 249, 244, 238, 251, 255,
	];
	static readonly byte[] RunDefault =
	[
		198, 197, 196, 146, 198, 204, 169, 142, 130, 136, 149, 149, 191, 249,
		135, 201, 181, 154, 98, 117, 132, 126, 146, 169, 184, 240, 246, 254,
	];
	static readonly byte[] ZigZag =
	[
		0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
		12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
		35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
		58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
	];
	static readonly byte[] ShortDefault =
	[
		225, 146, 172, 147, 214, 39, 156,
		204, 170, 119, 235, 140, 230, 228,
	];
	static readonly byte[] SizeDefault =
	[
		247, 210, 135, 68, 138, 220, 239, 246, 244, 184, 201, 44, 173, 221, 239, 253,
	];
	static readonly byte[] ShortUpdate =
	[
		253, 253, 254, 254, 254, 254, 254,
		245, 253, 254, 254, 254, 254, 254,
	];
}
