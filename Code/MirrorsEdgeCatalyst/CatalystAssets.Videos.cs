using System;
using System.IO;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

namespace Frostbite3.MirrorsEdgeCatalyst;

public static partial class CatalystAssets
{
	/// <summary>The films of the city's screens, the rendered cutscenes and the clips in the menus.</summary>
	public static IReadOnlyList<string> Videos => [.. Of( "LMSBillboardAsset" ).Concat( Of( "MovieTextureAsset" ) ).OrderBy( n => n )];

	/// <summary>Opens one; a cutscene is some hundred megabytes, so better on another thread. Null when it cannot be read.</summary>
	public static Video OpenVideo( string name ) => Host is not { } host ? null : Video.Open( host.Frostbite, name ) is { Width: > 0, Length: > 0 } v ? v : null;

	static Dictionary<string, List<string>> filmSounds; static readonly object filmSoundsGate = new();
	static IReadOnlyList<string> SoundsWith( FrostbiteFileSystem fs, string film ) { lock ( filmSoundsGate ) return (filmSounds ??= FilmSounds.Read( fs )).GetValueOrDefault( film ) ?? []; }

	/// <summary>
	/// One of the game's videos. The screens' films are VP6, which this decodes picture by picture (<see cref="Picture"/>), and so are three small
	/// ones of the menus; the rest are WebM files, for any player that can read a file (<see cref="WriteTo"/>).
	/// </summary>
	public sealed class Video
	{
		readonly FrostbiteFileSystem fs; readonly BillboardVideo screen; readonly Movie small; readonly WeakReference<Movie> large = new( null );
		public string Name { get; private init; }
		public int Width { get; private init; }
		public int Height { get; private init; }
		/// <summary>Seconds.</summary>
		public double Length { get; private init; }
		public double PicturesPerSecond { get; private init; }
		/// <summary>Whether it is a file for a player (<see cref="WriteTo"/>) and not decoded here.</summary>
		public bool IsFile => screen is null && small is null;
		/// <summary>The sizes it comes in, "1024 x 576"; the largest is the one shown.</summary>
		public IReadOnlyList<string> Sizes { get; private init; } = [];
		/// <summary>What can be heard with it: the languages of a cutscene, or the recordings the game's levels play with a screen's film. Empty for a silent one.</summary>
		public IReadOnlyList<string> Sounds { get; private init; } = [];
		/// <summary>The sound patch with a cutscene's music, which is not in the film: the game starts it with the film.</summary>
		public string Music { get; private init; }

		Video( FrostbiteFileSystem fs, BillboardVideo screen, Movie movie ) { this.fs = fs; this.screen = screen; if ( movie is { Vp6: true } ) small = movie; else large = new( movie ); }

		internal static Video Open( FrostbiteFileSystem fs, string name )
		{
			if ( fs.EbxRootType.GetValueOrDefault( name ) == "MovieTextureAsset" )
			{
				if ( Movie.Read( fs, name ) is not { } m || m.Tracks.FirstOrDefault( t => t.IsPicture ) is not { } p ) return null;
				return new( fs, null, m ) { Name = name, Width = p.Width, Height = p.Height, Length = m.Length, PicturesPerSecond = p.Rate, Sizes = [$"{p.Width} x {p.Height}"], Sounds = [.. m.Tracks.Where( t => t.IsSound ).Select( Tongue )], Music = m.Tracks.Any( t => t.IsSound ) ? SoundsWith( fs, name ).FirstOrDefault() : null };
			}
			var sizes = Billboard.Read( fs, name )?.Sizes.Select( id => BillboardVideo.Open( fs, id ) ).Where( v => v is not null ).OrderByDescending( v => v.Width * v.Height ).ToList();
			if ( sizes is not { Count: > 0 } ) return null; var best = sizes[0];
			return new( fs, best, null ) { Name = name, Width = best.Width, Height = best.Height, Length = best.Length, PicturesPerSecond = best.Frames / best.Length, Sizes = [.. sizes.Select( s => $"{s.Width} x {s.Height}" )], Sounds = SoundsWith( fs, name ) };
		}

		static string Tongue( Movie.Track t ) => t.Language switch { "ENG" => "English", "FRA" => "French", "ITA" => "Italian", "DEU" => "German", "ESP" => "Spanish", "JPN" => "Japanese", "RUS" => "Russian", "" => "Sound", var other => other };

		// its hundred megabytes are only held while somebody else holds them too
		Movie Whole() { if ( large.TryGetTarget( out var m ) ) return m; m = Movie.Read( fs, Name ); large.SetTarget( m ); return m; }

		/// <summary>The picture as a WebM file, without the sound, which no player knows.</summary>
		public void WriteTo( Stream file ) => Whole()?.WriteTo( file );

		Vp6Decoder decoder; int last = -1; uint[] pixels;

		/// <summary>The picture at a moment, red first; the same array every time. Null when it is the one given last, or cannot be decoded. Not from two threads at once.</summary>
		public uint[] Picture( double seconds )
		{
			if ( IsFile ) return null;
			int wanted = screen?.FrameAt( Math.Clamp( seconds, 0, Length * 0.9999 ) ) ?? Math.Clamp( (int)(seconds * PicturesPerSecond), 0, small.Pictures.Count - 1 ); if ( wanted == last ) return null;
			int key = wanted; if ( screen is not null ) key = screen.KeyOf( wanted ); else while ( key > 0 && !Vp6Decoder.IsKey( small.Data.AsSpan( small.Pictures[key].At, small.Pictures[key].Size ) ) ) key--;
			int from = decoder is not null && last >= key && last < wanted ? last + 1 : key; decoder ??= new(); VideoFrame picture = null;
			for ( int i = from; i <= wanted; i++ )
			{
				var (data, at, size) = screen is null ? (small.Data, small.Pictures[i].At, small.Pictures[i].Size) : screen.Picture( i ) ?? default;
				picture = data is null ? null : decoder.Decode( data, at, size ); if ( picture is null ) { decoder = null; last = -1; return null; }
			}
			last = wanted; if ( pixels?.Length != picture.Width * picture.Height ) pixels = new uint[picture.Width * picture.Height];
			picture.ToRgba( pixels ); return pixels;
		}

		/// <summary>
		/// One of its <see cref="Sounds"/> in stereo, left and right in turn, from the film's first moment on, a cutscene's with its music. Null
		/// when it cannot be read.
		/// </summary>
		public SoundSamples Sound( int which )
		{
			if ( which < 0 || which >= Sounds.Count ) return null;
			if ( !IsFile ) return Stereo( Recording( Sounds[which] ) );
			var m = Whole(); if ( m?.Tracks.Where( t => t.IsSound ).ElementAtOrDefault( which ) is not { } track ) return null;
			if ( track.Codec == "A_SND9/EAXA" ) return Stereo( m.Adpcm( track ) );
			var channels = m.Sound( track ); float[] mixed = null; m = null;
			for ( int c = 0; c < channels.Length; c++ )
			{
				var (left, right) = Share( c, channels.Length ); if ( left == 0 && right == 0 ) continue; var one = channels[c].Samples().Data; channels[c] = null;
				mixed ??= new float[one.Length * 2]; int frames = Math.Min( one.Length, mixed.Length / 2 ); for ( int i = 0; i < frames; i++ ) { mixed[i * 2] += one[i] * left; mixed[i * 2 + 1] += one[i] * right; }
			}
			if ( mixed is null ) return null;
			if ( Music is not null && Played( Music ) is var (wave, gain) && Stereo( Recording( wave ) ) is { } music && music.Rate == (int)track.Rate ) for ( int i = 0; i < mixed.Length && i < music.Data.Length; i++ ) mixed[i] += music.Data[i] * gain;
			return new SoundSamples { Rate = (int)track.Rate, Channels = 2, Data = Whole( mixed ) };
		}

		SoundSamples Recording( string wave ) => Formats.Sounds.Open( fs, wave )?.Read( 0 );

		/// <summary>What a cutscene's music patch plays, and how loud: as the game's window has it when nothing else is heard. The film's own voices are taken as they are; how loud the game plays those is not read.</summary>
		(string Wave, float Gain)? Played( string patch )
		{
			if ( fs.ReadEbx( patch ) is not { } p || p.Objects.FirstOrDefault( o => o?.Type == "SamplerNodeData" && o["Wave"] is EbxPointer { Kind: EbxPointerKind.External } ) is not { } sampler || !fs.EbxByGuid.TryGetValue( ((EbxPointer)sampler["Wave"]).FileGuid, out var wave ) ) return null;
			var g = SoundGraph.Read( fs, patch ); var speaker = g?.Outputs.FirstOrDefault(); if ( speaker is null ) return (wave, 1); return (wave, speaker.Hdr ? HdrWindow.Read( fs ).Gain( g.Loudness + speaker.Gain ) : MathF.Pow( 10, speaker.Gain / 20 ));
		}

		/// <summary>
		/// How much of a channel goes left and right. Six are left, centre, right, the two behind and the low effects: the languages of a
		/// cutscene differ in the second by all of it, the first goes with the fourth and the third with the fifth, and the last has nothing
		/// above the bass. Mixed down as is usual (3 dB less of the centre and of those behind, the low effects left out): that part is ours,
		/// the game's own mix for two speakers is not read.
		/// </summary>
		static (float Left, float Right) Share( int channel, int of ) => (of, channel) switch { (1, _) or (6, 1) => (of == 1 ? 1 : 0.707f, of == 1 ? 1 : 0.707f), (6, 0) => (1, 0), (6, 2) => (0, 1), (6, 3) => (0.707f, 0), (6, 4) => (0, 0.707f), (6, 5) => (0, 0), _ => channel % 2 == 0 ? (1, 0) : (0, 1) };

		static SoundSamples Stereo( SoundSamples s )
		{
			if ( s is null || s.Channels == 2 ) return s; int frames = s.Data.Length / s.Channels; var mixed = new float[frames * 2];
			for ( int c = 0; c < s.Channels; c++ ) { var (left, right) = Share( c, s.Channels ); for ( int i = 0; i < frames; i++ ) { float x = s.Data[i * s.Channels + c]; mixed[i * 2] += x * left; mixed[i * 2 + 1] += x * right; } }
			return new SoundSamples { Rate = s.Rate, Channels = 2, Data = Whole( mixed ) };
		}

		/// <summary>As whole numbers, all of it quieter where a sum went over the top.</summary>
		static short[] Whole( float[] mixed ) { float top = 32767; foreach ( var x in mixed ) top = Math.Max( top, Math.Abs( x ) ); float by = 32767 / top; var to = new short[mixed.Length]; for ( int i = 0; i < to.Length; i++ ) to[i] = (short)(mixed[i] * by); return to; }
	}
}
