using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Frostbite3.Formats;

/// <summary>
/// Read-only access to the game install. In s&amp;box this wraps the mount's BaseFileSystem, in the
/// probe tool it wraps System.IO. Paths are relative to the install root with forward slashes.
/// </summary>
public interface IGameFiles
{
	bool FileExists( string path );
	Stream OpenRead( string path );
}

/// <summary>
/// The content-addressed store: every cas.cat under Data/ and Patch/ maps a SHA-1 to a byte range
/// in one of its cas_NN.cas archives. Patch catalogs also hold "patch entries", which rebuild a
/// resource from a base resource plus a delta.
/// </summary>
public class CasStore
{
	readonly IGameFiles files;
	readonly List<string> archives = new();
	readonly Dictionary<Sha1, (int Archive, uint Offset, uint Size)> entries = new();
	readonly Dictionary<Sha1, (Sha1 Base, Sha1 Delta)> patches = new();

	public int EntryCount => entries.Count;
	public int PatchCount => patches.Count;

	public CasStore( IGameFiles files ) => this.files = files;

	/// <summary>Load one catalog, e.g. "Patch/Win32/gameconfigurations/anchorinstallpackage/cas.cat".</summary>
	public bool LoadCatalog( string catPath )
	{
		if ( !files.FileExists( catPath ) ) return false;

		byte[] data;
		using ( var s = files.OpenRead( catPath ) )
		{
			data = new byte[s.Length];
			s.ReadExactly( data );
		}

		// Catalogs carry the same 0x22C-byte signed header as the tocs.
		int pos = DbObject.IsSigned( data ) ? 0x22C : 0;
		if ( Encoding.ASCII.GetString( data, pos, 16 ) != "NyanNyanNyanNyan" )
			throw new InvalidDataException( $"{catPath}: not a cas catalog" );

		uint resourceCount = BitConverter.ToUInt32( data, pos + 16 );
		uint patchCount = BitConverter.ToUInt32( data, pos + 20 );
		pos += 24;
		string dir = catPath[..(catPath.LastIndexOf( '/' ) + 1)];
		var archiveIds = new Dictionary<int, int>();

		for ( int i = 0; i < resourceCount; i++ )
		{
			var sha1 = new Sha1( data.AsSpan( pos, 20 ) );
			uint offset = BitConverter.ToUInt32( data, pos + 20 );
			uint size = BitConverter.ToUInt32( data, pos + 24 );
			// +28 logical offset, unused here
			int archive = BitConverter.ToInt32( data, pos + 32 ) & 0xFF;
			pos += 36;

			if ( !archiveIds.TryGetValue( archive, out int id ) )
			{
				id = archives.Count;
				archives.Add( $"{dir}cas_{archive:D2}.cas" );
				archiveIds[archive] = id;
			}
			// Later catalogs (Patch) win over earlier ones (Data).
			entries[sha1] = (id, offset, size);
		}

		for ( int i = 0; i < patchCount; i++ )
		{
			var sha1 = new Sha1( data.AsSpan( pos, 20 ) );
			var baseSha1 = new Sha1( data.AsSpan( pos + 20, 20 ) );
			var deltaSha1 = new Sha1( data.AsSpan( pos + 40, 20 ) );
			pos += 60;
			patches[sha1] = (baseSha1, deltaSha1);
		}

		return true;
	}

	public bool Contains( Sha1 sha1 ) => entries.ContainsKey( sha1 ) || patches.ContainsKey( sha1 );

	/// <summary>Read and decompress the resource stored under this SHA-1.</summary>
	public byte[] Read( Sha1 sha1 )
	{
		if ( patches.TryGetValue( sha1, out var patch ) )
			return ReadPatched( patch.Base, patch.Delta );

		if ( !entries.TryGetValue( sha1, out var e ) )
			throw new FileNotFoundException( $"CAS entry {sha1} is in no catalog" );

		return DecodeBlocks( ReadRaw( e ) );
	}

	/// <summary>
	/// Decode only the first block of an unpatched resource (blocks are at most 64 KiB), reading no
	/// more from disk than that block. Enough for any header; used to index every EBX partition guid.
	/// </summary>
	public byte[] ReadFirstBlock( Sha1 sha1 )
	{
		if ( patches.ContainsKey( sha1 ) || !entries.TryGetValue( sha1, out var e ) )
			return Read( sha1 );

		var header = new byte[8];
		ReadArchive( e.Archive, e.Offset, header );
		int hp = 0;
		ReadBlockHeader( header, ref hp, out _, out _, out int stored );
		var block = new byte[8 + stored];
		header.CopyTo( block, 0 );
		ReadArchive( e.Archive, e.Offset + 8, block.AsSpan( 8 ) );
		int bp = 0;
		return DecodeBlock( block, ref bp );
	}

	/// <summary>Decode a run of CAS blocks. Inline bundle data (idata) is stored the same way.</summary>
	public static byte[] DecodeBlocks( byte[] raw )
	{
		var output = new MemoryStream();
		int pos = 0;
		while ( pos < raw.Length )
			WriteBlock( raw, ref pos, output );
		return output.ToArray();
	}

	/// <summary>
	/// Rebuild a patched resource. The delta stream is a list of instructions that copy base blocks,
	/// splice delta blocks into them or skip them; whatever base blocks remain are appended.
	/// </summary>
	public byte[] ReadPatched( Sha1 baseSha1, Sha1 deltaSha1 )
	{
		if ( !entries.TryGetValue( baseSha1, out var be ) )
			throw new FileNotFoundException( $"Patch base {baseSha1} is in no catalog" );
		if ( !entries.TryGetValue( deltaSha1, out var de ) )
			throw new FileNotFoundException( $"Patch delta {deltaSha1} is in no catalog" );

		var baseData = ReadRaw( be );
		var delta = ReadRaw( de );
		var output = new MemoryStream();
		int bp = 0, dp = 0;

		while ( dp < delta.Length )
		{
			uint header = BinaryPrimitives.ReadUInt32BigEndian( delta.AsSpan( dp ) );
			dp += 4;
			int blockType = (int)(header >> 28);
			int count = (int)(header & 0x0FFFFFFF);

			switch ( blockType )
			{
				case 0: // copy base blocks
					while ( count-- > 0 ) WriteBlock( baseData, ref bp, output );
					break;

				case 1: // splice delta blocks into one base block
					{
						var baseBlock = DecodeBlock( baseData, ref bp );
						int basePos = 0;
						while ( count-- > 0 )
						{
							int offset = BinaryPrimitives.ReadUInt16BigEndian( delta.AsSpan( dp ) );
							int skip = BinaryPrimitives.ReadUInt16BigEndian( delta.AsSpan( dp + 2 ) );
							dp += 4;
							output.Write( baseBlock, basePos, offset - basePos );
							basePos = offset;
							WriteBlock( delta, ref dp, output );
							basePos += skip;
						}
						output.Write( baseBlock, basePos, baseBlock.Length - basePos );
						break;
					}

				case 2: // byte-level edit of one base block
					{
						var baseBlock = DecodeBlock( baseData, ref bp );
						int newSize = BinaryPrimitives.ReadUInt16BigEndian( delta.AsSpan( dp ) ) + 1;
						dp += 2;
						var result = new byte[newSize];
						int start = dp, outPos = 0, basePos = 0;
						while ( dp - start < count )
						{
							int offset = BinaryPrimitives.ReadUInt16BigEndian( delta.AsSpan( dp ) );
							int skip = delta[dp + 2];
							int add = delta[dp + 3];
							dp += 4;
							int copy = offset - basePos;
							Array.Copy( baseBlock, basePos, result, outPos, copy );
							outPos += copy;
							basePos = offset + skip;
							Array.Copy( delta, dp, result, outPos, add );
							dp += add;
							outPos += add;
						}
						Array.Copy( baseBlock, basePos, result, outPos, newSize - outPos );
						output.Write( result );
						break;
					}

				case 3: // delta blocks only
					while ( count-- > 0 ) WriteBlock( delta, ref dp, output );
					break;

				case 4: // drop base blocks
					while ( count-- > 0 ) SkipBlock( baseData, ref bp );
					break;

				default:
					throw new InvalidDataException( $"Unknown patch block type {blockType}" );
			}
		}

		while ( bp < baseData.Length )
			WriteBlock( baseData, ref bp, output );

		return output.ToArray();
	}

	readonly Dictionary<int, Stream> openArchives = new();

	/// <summary>Read a byte range from an archive. One open stream per archive, shared under a lock.</summary>
	void ReadArchive( int archive, long offset, Span<byte> into )
	{
		lock ( openArchives )
		{
			if ( !openArchives.TryGetValue( archive, out var s ) )
				openArchives[archive] = s = files.OpenRead( archives[archive] );
			s.Position = offset;
			s.ReadExactly( into );
		}
	}

	/// <summary>Close every archive stream; reads reopen them on demand.</summary>
	public void CloseArchives()
	{
		lock ( openArchives )
		{
			foreach ( var s in openArchives.Values ) s.Dispose();
			openArchives.Clear();
		}
	}

	byte[] ReadRaw( (int Archive, uint Offset, uint Size) e )
	{
		var buffer = new byte[e.Size];
		ReadArchive( e.Archive, e.Offset, buffer );
		return buffer;
	}

	static void WriteBlock( byte[] src, ref int pos, MemoryStream output ) => output.Write( DecodeBlock( src, ref pos ) );

	static void SkipBlock( byte[] src, ref int pos )
	{
		ReadBlockHeader( src, ref pos, out _, out _, out int size );
		pos += size;
	}

	/// <summary>
	/// Block header: uint32 BE decompressed size, uint16 LE compression (low 7 bits = codec, high
	/// byte's low nibble = bits 16-19 of the stored size), uint16 BE stored size.
	/// </summary>
	static void ReadBlockHeader( byte[] src, ref int pos, out int decompressed, out int codec, out int stored )
	{
		uint d = BinaryPrimitives.ReadUInt32BigEndian( src.AsSpan( pos ) );
		ushort c = BinaryPrimitives.ReadUInt16LittleEndian( src.AsSpan( pos + 4 ) );
		stored = BinaryPrimitives.ReadUInt16BigEndian( src.AsSpan( pos + 6 ) );
		pos += 8;
		int flags = c >> 8;
		if ( (flags & 0x0F) != 0 ) stored += (flags & 0x0F) << 16;
		decompressed = (int)(d & 0x00FFFFFF);
		codec = c & 0x7F;
	}

	static byte[] DecodeBlock( byte[] src, ref int pos )
	{
		ReadBlockHeader( src, ref pos, out int decompressed, out int codec, out int stored );
		var result = new byte[decompressed];
		switch ( codec )
		{
			case 0x00:
				Array.Copy( src, pos, result, 0, decompressed );
				break;
			case 0x09:
				Lz4.Decompress( src.AsSpan( pos, stored ), result );
				break;
			default:
				throw new NotSupportedException( $"CAS codec 0x{codec:X2} is not implemented (blocks stored plain or in LZ4 are)" );
		}
		pos += stored;
		return result;
	}
}
