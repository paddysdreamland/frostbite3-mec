using System;
using System.IO;

namespace Frostbite3.Formats;

/// <summary>
/// LZ4 block-format decompressor in plain C#. Catalyst's CAS blocks are either stored or LZ4
/// (compression type 0x09), so this is the only codec the mount needs; s&amp;box code cannot load
/// a native lz4/zstd/oodle library.
/// </summary>
public static class Lz4
{
	public static void Decompress( ReadOnlySpan<byte> src, Span<byte> dst )
	{
		int ip = 0, op = 0;
		while ( ip < src.Length )
		{
			int token = src[ip++];

			int literals = token >> 4;
			if ( literals == 15 )
			{
				int b;
				do { b = src[ip++]; literals += b; } while ( b == 255 );
			}
			src.Slice( ip, literals ).CopyTo( dst[op..] );
			ip += literals;
			op += literals;

			if ( ip >= src.Length )
				break; // last sequence has no match part

			int offset = src[ip] | (src[ip + 1] << 8);
			ip += 2;
			if ( offset == 0 )
				throw new InvalidDataException( "LZ4: zero match offset" );

			int match = (token & 0x0F) + 4;
			if ( (token & 0x0F) == 15 )
			{
				int b;
				do { b = src[ip++]; match += b; } while ( b == 255 );
			}

			int from = op - offset;
			if ( from < 0 )
				throw new InvalidDataException( "LZ4: match before start of output" );

			if ( offset >= match )
			{
				dst.Slice( from, match ).CopyTo( dst[op..] );
				op += match;
			}
			else
			{
				// overlapping copy must go byte by byte
				for ( int i = 0; i < match; i++ )
					dst[op++] = dst[from + i];
			}
		}

		if ( op != dst.Length )
			throw new InvalidDataException( $"LZ4: produced {op} bytes, expected {dst.Length}" );
	}
}
