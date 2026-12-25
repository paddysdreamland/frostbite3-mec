using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Frostbite3.Formats;

/// <summary>
/// A MovieTextureAsset: the story's rendered cutscenes, the clips in the menus. Its chunk is a plain WebM file (VP8 pictures; a second
/// picture track, "EAA", is the first one's opacity), of three small ones a plain EA film with VP6 pictures. The cutscenes speak seven
/// languages: a track of EA's own sound for each, six channels, which no player knows (<see cref="Sound"/>).
/// </summary>
public sealed class Movie
{
	public string Name { get; private set; }
	/// <summary>The film as it lies in the game: a WebM file, or EA's own when <see cref="Vp6"/>.</summary>
	public byte[] Data { get; private set; }
	public bool Vp6 { get; private set; }
	/// <summary>Lines under the picture: the text's name in the language files, when and how long.</summary>
	public IReadOnlyList<(string Text, float Time, float Duration)> Subtitles { get; private set; } = [];

	/// <summary>One track in the file.</summary>
	public sealed class Track
	{
		public int Number, Width, Height, Channels; public string Codec = "", Language = "";
		/// <summary>Samples or pictures a second.</summary>
		public double Rate;
		public bool IsPicture => Width > 0; public bool IsSound => Codec.StartsWith( "A_SND9/" );
	}
	public IReadOnlyList<Track> Tracks { get; private set; } = [];
	/// <summary>Seconds.</summary>
	public double Length { get; private set; }

	/// <summary>Null when it is not a film or its chunk is not in the install.</summary>
	public static Movie Read( FrostbiteFileSystem fs, string name )
	{
		if ( fs.ReadEbx( name )?.Root is not { Type: "MovieTextureAsset" } root || root["ChunkGuid"] is not Guid id || !fs.Chunks.TryGetValue( id, out var entry ) ) return null;
		var m = new Movie { Name = name, Data = fs.Read( entry ), Vp6 = root.Get<bool>( "HasVp6" ) }; if ( m.Data is null ) return null;
		m.Subtitles = root.List( "Subtitles" ).OfType<EbxObject>().Select( s => (s["StringId"]?.ToString() ?? "", s.Get<float>( "Time" ), s.Get<float>( "Duration" )) ).ToList();
		if ( m.Vp6 ) m.ReadPictures(); else m.ReadHead();
		return m;
	}

	// ---- EA's own film: blocks of a name and a size, the first with the pictures' size and pace, then one for each picture, some of them whole ones ----

	/// <summary>Where each VP6 picture lies.</summary>
	public IReadOnlyList<(int At, int Size)> Pictures { get; private set; } = [];

	void ReadPictures()
	{
		var all = new List<(int, int)>(); var t = new Track { Codec = "VP6" };
		for ( int at = 0; at + 8 <= Data.Length; )
		{
			string kind = Encoding.ASCII.GetString( Data, at, 4 ); int size = BitConverter.ToInt32( Data, at + 4 ); if ( size < 8 || at + size > Data.Length ) break;
			if ( kind == "MVhd" && size >= 32 ) { (t.Width, t.Height) = (BitConverter.ToUInt16( Data, at + 12 ), BitConverter.ToUInt16( Data, at + 14 )); t.Rate = BitConverter.ToUInt32( Data, at + 24 ) / (double)Math.Max( BitConverter.ToUInt32( Data, at + 28 ), 1 ); }
			else if ( kind is "MV0K" or "MV0F" ) all.Add( (at + 8, size - 8) );
			at += size;
		}
		Pictures = all; Tracks = [t]; Length = t.Rate > 0 ? all.Count / t.Rate : 0;
	}

	// ---- the WebM file: elements of an id, a size and what is in them, one inside the other ----

	const uint Segment = 0x18538067, Info = 0x1549A966, Heads = 0x1654AE6B, Head = 0xAE, Cluster = 0x1F43B675, Group = 0xA0, Block = 0xA1, Simple = 0xA3;

	/// <summary>The elements between two places. A size of all ones reaches to the end.</summary>
	IEnumerable<(uint Id, int At, int End)> Elements( int at, int end )
	{
		while ( at < end )
		{
			int l = Leading( at ); if ( l > 4 || at + l >= end ) yield break;
			uint id = 0; for ( int i = 0; i < l; i++ ) id = id << 8 | Data[at + i]; at += l;
			int s = Leading( at ); if ( s > 8 || at + s > end ) yield break;
			long size = Data[at] & (0xFF >> s); for ( int i = 1; i < s; i++ ) size = size << 8 | Data[at + i]; at += s;
			if ( size == (1L << 7 * s) - 1 || at + size > end ) size = end - at;
			yield return (id, at, at + (int)size); at += (int)size;
		}
	}
	int Leading( int at ) { int l = 1; while ( l <= 8 && (Data[at] & (0x80 >> (l - 1))) == 0 ) l++; return l; }
	long Whole( int at, int end ) { long v = 0; for ( ; at < end; at++ ) v = v << 8 | Data[at]; return v; }
	double Real( int at, int end ) => end - at == 8 ? BitConverter.Int64BitsToDouble( Whole( at, end ) ) : end - at == 4 ? BitConverter.Int32BitsToSingle( (int)Whole( at, end ) ) : 0;
	string Words( int at, int end ) => Encoding.ASCII.GetString( Data, at, end - at ).TrimEnd( '\0' );

	void ReadHead()
	{
		var tracks = new List<Track>(); double unit = 1000000, length = 0;
		foreach ( var (id, at, end) in Elements( 0, Data.Length ).Where( e => e.Id == Segment ).SelectMany( e => Elements( e.At, e.End ) ) )
		{
			if ( id == Cluster ) break;
			if ( id == Info ) foreach ( var i in Elements( at, end ) ) { if ( i.Id == 0x2AD7B1 ) unit = Whole( i.At, i.End ); else if ( i.Id == 0x4489 ) length = Real( i.At, i.End ); }
			if ( id != Heads ) continue;
			foreach ( var h in Elements( at, end ).Where( e => e.Id == Head ) )
			{
				var t = new Track(); tracks.Add( t );
				foreach ( var e in Elements( h.At, h.End ).SelectMany( e => e.Id is 0xE0 or 0xE1 ? Elements( e.At, e.End ) : [e] ) )
					switch ( e.Id )
					{
						case 0xD7: t.Number = (int)Whole( e.At, e.End ); break;
						case 0x86: t.Codec = Words( e.At, e.End ); break;
						case 0x22B59C: t.Language = Words( e.At, e.End ); break;
						case 0xB0: t.Width = (int)Whole( e.At, e.End ); break;
						case 0xBA: t.Height = (int)Whole( e.At, e.End ); break;
						case 0x9F: t.Channels = (int)Whole( e.At, e.End ); break;
						case 0xB5: t.Rate = Real( e.At, e.End ); break;
						case 0x23E383: t.Rate = 1e9 / Math.Max( Whole( e.At, e.End ), 1 ); break;
					}
			}
		}
		Tracks = tracks; Length = length * unit / 1e9;
	}

	/// <summary>
	/// The film's picture as a WebM file other players take and can wind in: the first picture track without the rest (s&box's player opens
	/// no file with a sound it does not know), a cluster of its own for every picture that needs none before it, and an index in front. The
	/// game's file is one cluster from beginning to end, has no index, and marks those pictures with a bit that means something else; VP8
	/// says itself which they are. Its number is 1: half of the game's say 0, which a player does not take. The pictures stay as they are.
	/// </summary>
	public void WriteTo( System.IO.Stream file )
	{
		var parts = Elements( 0, Data.Length ).Where( e => e.Id == Segment ).SelectMany( e => Elements( e.At, e.End ) ).ToList(); if ( Tracks.FirstOrDefault( t => t.IsPicture ) is not { } kept ) return;
		var head = parts.Where( e => e.Id == Heads ).SelectMany( e => Elements( e.At, e.End ) ).FirstOrDefault( h => h.Id == Head && Elements( h.At, h.End ).Any( n => n.Id == 0xD7 && Whole( n.At, n.End ) == kept.Number ) );
		var groups = new List<(long Time, List<(int At, int End, int After)> Blocks, long Size)>();
		foreach ( var c in parts.Where( e => e.Id == Cluster ) )
		{
			long time = 0;
			foreach ( var b in Elements( c.At, c.End ) )
			{
				if ( b.Id == 0xE7 ) time = Whole( b.At, b.End ); if ( b.Id != Simple || b.End - b.At < 5 || (Data[b.At] & 0x7F) != kept.Number ) continue;
				long at = time + (short)(Data[b.At + 1] << 8 | Data[b.At + 2]); if ( groups.Count == 0 || (Data[b.At + 4] & 1) == 0 || at - groups[^1].Time > 30000 ) groups.Add( (at, new(), 0) );
				var g = groups[^1]; g.Blocks.Add( (b.At, b.End, (int)(at - g.Time)) ); groups[^1] = (g.Time, g.Blocks, g.Size + 1 + 8 + b.End - b.At);
			}
		}
		void Bytes( long v, int n ) { for ( n--; n >= 0; n-- ) file.WriteByte( (byte)(v >> n * 8) ); }
		void Open( uint id, long size ) { int n = 4; while ( n > 1 && id >> (n - 1) * 8 == 0 ) n--; Bytes( id, n ); Bytes( size | 1L << 56, 8 ); }
		void Copy( uint id, int at, int end ) { Open( id, end - at ); file.Write( Data, at, end - at ); }

		foreach ( var e in Elements( 0, Data.Length ).TakeWhile( e => e.Id != Segment ) ) Copy( e.Id, e.At, e.End );
		var info = parts.FirstOrDefault( e => e.Id == Info ); long track = 1 + 8 + head.End - head.At;
		const int Time = 2 + 8, Row = 9 + Time + 9 + 3 + 10;                           // a moment; a row of the index: a moment, and in which track and where
		long before = 4 + 8 + info.End - info.At + 4 + 8 + track + 4 + 8 + groups.Count * (long)Row, all = before + groups.Sum( g => 4 + 8 + Time + g.Size );
		void Moment( uint id, long v ) { Bytes( id, 1 ); Bytes( 0x88, 1 ); Bytes( v, 8 ); }
		Open( Segment, all ); Copy( Info, info.At, info.End ); Open( Heads, track ); Open( Head, head.End - head.At ); int number = Elements( head.At, head.End ).First( n => n.Id == 0xD7 ).End - 1; file.Write( Data, head.At, number - head.At ); file.WriteByte( 1 ); file.Write( Data, number + 1, head.End - number - 1 );
		Open( 0x1C53BB6B, groups.Count * (long)Row ); long place = before;
		foreach ( var g in groups ) { Open( 0xBB, Row - 9 ); Moment( 0xB3, g.Time ); Open( 0xB7, 3 + 10 ); Bytes( 0xF7, 1 ); Bytes( 0x81, 1 ); Bytes( 1, 1 ); Moment( 0xF1, place ); place += 4 + 8 + Time + g.Size; }
		foreach ( var g in groups )
		{
			Open( Cluster, Time + g.Size ); Moment( 0xE7, g.Time );
			foreach ( var (at, end, after) in g.Blocks ) { Open( Simple, end - at ); file.WriteByte( 0x81 ); Bytes( after, 2 ); file.WriteByte( (byte)((Data[at + 4] & 1) == 0 ? 0x80 : 0) ); file.Write( Data, at + 4, end - at - 4 ); }
		}
	}

	/// <summary>What a track holds, block by block.</summary>
	IEnumerable<(int At, int End)> Blocks( int track )
	{
		foreach ( var c in Elements( 0, Data.Length ).Where( e => e.Id == Segment ).SelectMany( e => Elements( e.At, e.End ) ).Where( e => e.Id == Cluster ) )
			foreach ( var b in Elements( c.At, c.End ).SelectMany( e => e.Id == Group ? Elements( e.At, e.End ) : [e] ) )
				if ( b.Id is Block or Simple && Leading( b.At ) == 1 && (Data[b.At] & 0x7F) == track ) yield return (b.At + 4, b.End);
	}

	/// <summary>A sound track's block: a count of samples, where each channel begins, the channels. From and to of one of them.</summary>
	(int From, int To) Channel( int at, int end, int c, int channels )
	{
		int head = at + 4 + channels * 4; if ( head > end ) return (end, end);
		int from = head + (int)Whole( at + 4 + c * 4, at + 8 + c * 4 ), to = c + 1 < channels ? head + (int)Whole( at + 8 + c * 4, at + 12 + c * 4 ) : end;
		return from <= to && from >= head && to <= end ? (from, to) : (end, end);
	}

	/// <summary>
	/// A sound track in EA's XA ADPCM (A_SND9/EAXA; only the start screen's logo has one): 28 samples in 15 bytes, how much of the last two
	/// samples goes on and the scale in the first; or EE and those two and the 28 as they are.
	/// </summary>
	public SoundSamples Adpcm( Track track )
	{
		var all = Enumerable.Range( 0, track.Channels ).Select( _ => new List<short>() ).ToArray(); var last = new int[track.Channels]; var before = new int[track.Channels];
		foreach ( var (at, end) in Blocks( track.Number ) )
			for ( int c = 0; c < track.Channels; c++ )
			{
				var (i, to) = Channel( at, end, c, track.Channels ); short S( int o ) => (short)(Data[o] << 8 | Data[o + 1]);
				while ( i < to )
				{
					if ( Data[i] == 0xEE ) { if ( i + 61 > to ) break; for ( int k = 0; k < 28; k++ ) { before[c] = last[c]; last[c] = S( i + 5 + k * 2 ); all[c].Add( (short)last[c] ); } i += 61; continue; }
					if ( i + 15 > to ) break; int filter = Data[i] >> 4 & 3, scale = (Data[i] & 15) + 8;
					for ( int k = 0; k < 28; k++ )
					{
						int nibble = (k & 1) == 0 ? Data[i + 1 + k / 2] >> 4 : Data[i + 1 + k / 2] & 15, now = Math.Clamp( ((nibble << 28 >> scale) + last[c] * XaLast[filter] + before[c] * XaBefore[filter] + 128) >> 8, -32768, 32767 );
						before[c] = last[c]; last[c] = now; all[c].Add( (short)now );
					}
					i += 15;
				}
			}
		int n = all.Length > 0 ? all.Min( a => a.Count ) : 0; var data = new short[n * track.Channels]; for ( int c = 0; c < track.Channels; c++ ) for ( int i = 0; i < n; i++ ) data[i * track.Channels + c] = all[c][i];
		return new SoundSamples { Rate = (int)track.Rate, Channels = track.Channels, Data = data };
	}
	static readonly int[] XaLast = [0, 240, 460, 392], XaBefore = [0, 0, -208, -220];

	/// <summary>A sound track in EA's MPEG layer 3 (A_SND9/EAL3: the cutscenes' seven languages), each channel by itself.</summary>
	public Layer3[] Sound( Track track )
	{
		var all = Enumerable.Range( 0, track.Channels ).Select( _ => new Layer3( (int)track.Rate, 1 ) { Total = (int)Math.Round( Length * track.Rate ) } ).ToArray();
		foreach ( var (at, end) in Blocks( track.Number ) ) for ( int c = 0; c < track.Channels; c++ ) { var (from, to) = Channel( at, end, c, track.Channels ); all[c].AddOld( Data, from, to ); }
		return all;
	}
}
