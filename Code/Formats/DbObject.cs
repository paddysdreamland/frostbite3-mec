using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Frostbite3.Formats;

/// <summary>
/// Frostbite's binary "DbObject" key/value format, used by layout.toc, superbundle .toc files and
/// the bundle manifests inside .sb files. An object is a case-insensitive dictionary, a list is a
/// List&lt;object&gt;. Leaf values come back as bool, string, int, long, float, double, Guid,
/// Sha1 or byte[].
/// </summary>
public static class DbObject
{
	/// <summary>
	/// Signed tocs (layout.toc, *.toc) start with 0x00D1CE01 or 0x00D1CE03 and carry a 0x22C byte
	/// signature header. Nothing in it is needed to read the file, and Catalyst does not encrypt.
	/// </summary>
	public static object ReadSigned( byte[] data )
	{
		int pos = IsSigned( data ) ? 0x22C : 0;
		return Read( data, ref pos, out _ );
	}

	public static bool IsSigned( byte[] data )
		=> data.Length >= 0x22C && data[0] == 0x00 && data[1] == 0xD1 && data[2] == 0xCE && (data[3] == 0x01 || data[3] == 0x03);

	public static object Read( byte[] data, ref int pos, out string name )
	{
		name = "";
		byte header = data[pos++];
		int type = header & 0x1F;
		if ( type == 0 )
			return null;

		if ( (header & 0x80) == 0 )
			name = ReadCString( data, ref pos );

		switch ( type )
		{
			case 1: // list
				{
					long size = Read7Bit( data, ref pos );
					long end = pos + size;
					var list = new List<object>();
					while ( pos < end )
					{
						var value = Read( data, ref pos, out _ );
						if ( value is null ) break;
						list.Add( value );
					}
					pos = (int)end;
					return list;
				}
			case 2: // object
				{
					long size = Read7Bit( data, ref pos );
					long end = pos + size;
					var dict = new Dictionary<string, object>( StringComparer.OrdinalIgnoreCase );
					while ( pos < end )
					{
						var value = Read( data, ref pos, out var key );
						if ( value is null ) break;
						dict[key] = value;
					}
					pos = (int)end;
					return dict;
				}
			case 6: return data[pos++] == 1;
			case 7:
				{
					int len = (int)Read7Bit( data, ref pos );
					var s = Encoding.UTF8.GetString( data, pos, len ).TrimEnd( '\0' );
					pos += len;
					return s;
				}
			case 8: { int v = BitConverter.ToInt32( data, pos ); pos += 4; return v; }
			case 9: { long v = BitConverter.ToInt64( data, pos ); pos += 8; return v; }
			case 11: { float v = BitConverter.ToSingle( data, pos ); pos += 4; return v; }
			case 12: { double v = BitConverter.ToDouble( data, pos ); pos += 8; return v; }
			case 15: { var v = new Guid( data.AsSpan( pos, 16 ) ); pos += 16; return v; }
			case 16: { var v = new Sha1( data.AsSpan( pos, 20 ) ); pos += 20; return v; }
			case 19:
				{
					int len = (int)Read7Bit( data, ref pos );
					var v = data.AsSpan( pos, len ).ToArray();
					pos += len;
					return v;
				}
			default:
				throw new InvalidDataException( $"Unknown DbObject type {type} at {pos - 1}" );
		}
	}

	static string ReadCString( byte[] data, ref int pos )
	{
		int start = pos;
		while ( data[pos] != 0 ) pos++;
		var s = Encoding.UTF8.GetString( data, start, pos - start );
		pos++;
		return s;
	}

	static long Read7Bit( byte[] data, ref int pos )
	{
		long result = 0;
		int shift = 0;
		while ( true )
		{
			byte b = data[pos++];
			result |= (long)(b & 0x7F) << shift;
			if ( (b & 0x80) == 0 ) return result;
			shift += 7;
		}
	}

	// Convenience accessors for the untyped tree.

	public static T Get<T>( this Dictionary<string, object> obj, string key, T fallback = default )
	{
		if ( obj is null || !obj.TryGetValue( key, out var v ) || v is null ) return fallback;
		if ( v is T t ) return t;
		// ints and longs are used interchangeably across Frostbite versions
		if ( typeof( T ) == typeof( long ) && v is int i ) return (T)(object)(long)i;
		if ( typeof( T ) == typeof( int ) && v is long l ) return (T)(object)(int)l;
		return fallback;
	}

	public static List<object> List( this Dictionary<string, object> obj, string key )
		=> obj.Get<List<object>>( key ) ?? new List<object>();
}

/// <summary>A 20-byte SHA-1, used to address CAS data.</summary>
public readonly struct Sha1 : IEquatable<Sha1>
{
	readonly ulong a, b;
	readonly uint c;

	public Sha1( ReadOnlySpan<byte> bytes )
	{
		a = BitConverter.ToUInt64( bytes );
		b = BitConverter.ToUInt64( bytes[8..] );
		c = BitConverter.ToUInt32( bytes[16..] );
	}

	public bool IsZero => a == 0 && b == 0 && c == 0;
	public bool Equals( Sha1 o ) => a == o.a && b == o.b && c == o.c;
	public override bool Equals( object obj ) => obj is Sha1 o && Equals( o );
	public override int GetHashCode() => HashCode.Combine( a, b, c );
	public static bool operator ==( Sha1 x, Sha1 y ) => x.Equals( y );
	public static bool operator !=( Sha1 x, Sha1 y ) => !x.Equals( y );

	public override string ToString()
	{
		Span<byte> bytes = stackalloc byte[20];
		BitConverter.TryWriteBytes( bytes, a );
		BitConverter.TryWriteBytes( bytes[8..], b );
		BitConverter.TryWriteBytes( bytes[16..], c );
		return Convert.ToHexString( bytes );
	}
}
