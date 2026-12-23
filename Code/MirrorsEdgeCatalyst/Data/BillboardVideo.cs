using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>
/// One size of a billboard's video (res type 0x86521D6C): a table of frames, each somewhere in two-megabyte chunks, with a key
/// frame every second. A frame is a small packed block (always four bytes of no known use), then a VP6 picture.
/// </summary>
public sealed class BillboardVideo
{
	public const uint ResType = 0x86521D6C;

	public string Name { get; private set; }
	public int Frames => frames.Length;
	public int Width { get; private set; }
	public int Height { get; private set; }
	/// <summary>Seconds it lasts.</summary>
	public double Length { get; private set; }

	FrostbiteFileSystem fs; Guid[] chunks; (int Chunk, int Offset, int Size, double Start)[] frames; int[] keys;
	readonly object reading = new(); readonly Dictionary<int, byte[]> held = new();

	public static BillboardVideo Open( FrostbiteFileSystem fs, ulong resource ) => fs.ResByRid.TryGetValue( resource, out var res ) ? Open( fs, res.Name ) : null;

	public static BillboardVideo Open( FrostbiteFileSystem fs, string name )
	{
		if ( !fs.Res.TryGetValue( name, out var res ) || res.ResType != ResType ) return null;
		var d = fs.Read( res ); int I( int at ) => BitConverter.ToInt32( d, at );
		int count = I( 4 ), pieces = I( 8 ), seconds = I( 0 ), table = I( 0x20 ), list = I( 0x30 );
		if ( count <= 0 || pieces <= 0 || table + (count + 1) * 24 > d.Length || list + pieces * 20 > d.Length ) return null;
		var v = new BillboardVideo { Name = name, fs = fs, chunks = Enumerable.Range( 0, pieces ).Select( i => new Guid( d.AsSpan( list + i * 20, 16 ) ) ).ToArray(), frames = new (int, int, int, double)[count] };
		double at = 0; for ( int i = 0; i < count; i++ ) { int t = table + i * 24; v.frames[i] = (I( t ), I( t + 4 ), I( t + 8 ), at); at += BitConverter.ToInt64( d, t + 16 ) / 1e9; }
		v.Length = at;
		// the seconds' own table: which frame each begins with
		int first = I( 0x18 ); v.keys = Enumerable.Range( 0, seconds ).Select( i => I( first + i * 32 + 12 ) ).Where( k => k >= 0 && k < count ).Distinct().Order().ToArray(); if ( v.keys.Length == 0 || v.keys[0] != 0 ) v.keys = [0, .. v.keys];
		if ( v.Picture( 0 ) is not { } p || !Vp6Decoder.IsKey( p.Data.AsSpan( p.Offset, p.Size ) ) || p.Size < 8 ) return null;
		(v.Width, v.Height) = (p.Data[p.Offset + 5] * 16, p.Data[p.Offset + 4] * 16);
		return v.Width > 0 && v.Height > 0 ? v : null;
	}

	/// <summary>The frame to show at a moment, the video over and over.</summary>
	public int FrameAt( double seconds )
	{
		double t = seconds % Length; if ( t < 0 ) t += Length;
		int lo = 0, hi = frames.Length - 1; while ( lo < hi ) { int mid = (lo + hi + 1) / 2; if ( frames[mid].Start <= t ) lo = mid; else hi = mid - 1; }
		return lo;
	}

	/// <summary>Seconds into the film at which a frame comes up.</summary>
	public double StartOf( int frame ) => frames[frame].Start;

	/// <summary>The key frame a frame hangs on.</summary>
	public int KeyOf( int frame ) { int i = Array.BinarySearch( keys, frame ); return keys[i >= 0 ? i : ~i - 1]; }

	/// <summary>A frame's picture data. Null when its chunk is missing.</summary>
	public (byte[] Data, int Offset, int Size)? Picture( int frame )
	{
		var (chunk, at, size, _) = frames[frame];
		lock ( reading )
		{
			if ( Chunk( chunk ) is not { } d ) return null;
			if ( at + size > d.Length )
			{
				// across into the next chunk, and who knows how many more
				var whole = new byte[size]; int done = 0;
				while ( done < size ) { if ( chunk >= chunks.Length || Chunk( chunk ) is not { } part ) return null; int n = Math.Min( size - done, part.Length - at ); if ( n > 0 ) Buffer.BlockCopy( part, at, whole, done, n ); done += Math.Max( n, 0 ); chunk++; at = 0; }
				(d, at) = (whole, 0);
			}
			int block = BitConverter.ToInt32( d, at ); if ( block < 0 || block + 8 > size ) return null;
			int length = BitConverter.ToInt32( d, at + 4 + block ); if ( length <= 0 || block + 8 + length > size ) return null;
			return (d, at + 8 + block, length);
		}
	}

	byte[] Chunk( int i )
	{
		if ( i < 0 || i >= chunks.Length ) return null;
		if ( held.TryGetValue( i, out var d ) ) return d;
		if ( !fs.Chunks.TryGetValue( chunks[i], out var entry ) ) return null;
		if ( held.Count >= 2 ) held.Remove( held.Keys.OrderByDescending( k => Math.Abs( k - i ) ).First() );
		return held[i] = fs.Read( entry );
	}
}
