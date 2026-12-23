using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

namespace ClubMusic;

/// <summary>
/// The club's music as the mount makes it: the patch run by <see cref="SoundGraphVoice"/>, made at half the level and played at twice
/// (CatalystMoverSounds.Roomy), every channel at one place (the mount gives each its own stream at the club). Endless: should the patch
/// ever end, it begins again.
/// </summary>
sealed class ClubSound
{
	public const string Patch = "me_music_diegetic_club2";
	public const int Rate = SoundGraphVoice.Rate, Step = SoundGraphVoice.Step;

	readonly SoundGraph graph; readonly SoundShelf shelf; Random random = new(); readonly uint light;
	readonly short[][] rows; SoundGraphVoice voice; long first;
	readonly ConcurrentQueue<Action> due = new();

	/// <summary>The patch this plays. Change it only through <see cref="Do"/>.</summary>
	public SoundGraph Graph => graph;

	/// <summary>The patch's full name in the install.</summary>
	public string Name { get; }
	/// <summary>Metres from the club's speakers: the patch's own fade and its light's closeness read it.</summary>
	public volatile float Distance = 8;
	/// <summary>Steps of ten milliseconds made so far.</summary>
	public long Made { get; private set; }

	ClubSound( string name, SoundGraph graph, SoundShelf shelf )
	{
		(Name, this.graph, this.shelf) = (name, graph, shelf);
		light = SoundGraph.Id( "LightIntensity" ); if ( !graph.Nodes.Where( n => n.Kind == "Send" ).SelectMany( n => n.Parts ).Any( p => !p.Event && p.Hash == light ) ) light = 0;
		rows = Enumerable.Range( 0, graph.Around ).Select( _ => new short[Step] ).ToArray();
	}

	/// <summary>Reads the install's index and the patch, and decodes the recordings it plays (kick, snare, cheer...) so none is read mid-play.</summary>
	public static ClubSound Open( string game, Action<string> say )
	{
		say( "Reading the install's index…" );
		var fs = new FrostbiteFileSystem( new DiskFiles( game ), CatalystProfile.Instance ); fs.Load(); fs.BuildGuidIndex();
		var name = fs.Ebx.Keys.Where( k => k.EndsWith( "/" + Patch, StringComparison.OrdinalIgnoreCase ) ).OrderBy( k => k.Length ).FirstOrDefault()
			?? throw new InvalidOperationException( $"{Patch} is not in this install." );
		say( "Reading the patch…" );
		var graph = SoundGraph.Read( fs, name ) ?? throw new InvalidOperationException( $"{name}: the mount's sound code cannot run this patch." );
		var shelf = new SoundShelf( fs, f => Task.FromResult( f() ) );
		say( "Decoding its recordings…" );
		var waves = graph.Nodes.Concat( graph.Nodes.SelectMany( n => n.Parts ) ).SelectMany( n => n.Waves.Append( n.Wave ) ).Concat( graph.Assets.Values );
		foreach ( var wave in waves.Where( w => w is not null ).Distinct() ) for ( int i = 0; i < (shelf.Open( wave )?.Count ?? 0); i++ ) shelf.Piece( wave, i );
		return new ClubSound( name, graph, shelf );
	}

	/// <summary>The next <paramref name="count"/> samples (a whole number of steps), one channel, full scale 1.</summary>
	public void Make( float[] into, int count )
	{
		for ( int at = 0; at + Step <= count; at += Step )
		{
			while ( due.TryDequeue( out var change ) ) change();
			if ( voice is null || voice.Over ) { first = Made; voice = new SoundGraphVoice( graph, shelf, random ) { Level = 0.5f, Distance = Distance, Watch = light, Keep = true }; }
			voice.Distance = Distance; voice.Read( rows, Step );
			for ( int i = 0; i < Step; i++ ) { int sum = 0; foreach ( var r in rows ) sum += r[i]; into[at + i] = sum * (2f / 32768); }
			Made++;
		}
	}

	/// <summary>Done to the patch on the sound's thread, before the next step is made.</summary>
	public void Do( Action change ) => due.Enqueue( change );

	/// <summary>From the top: a new voice, which reads what only a beginning reads (a number generator's Min and Max).</summary>
	public void Restart() => Do( () => voice = null );
	/// <summary>From the top, with the same random numbers every time it is given the same seed (the self-test's).</summary>
	public void Restart( int seed ) => Do( () => { random = new Random( seed ); shelf.Forget(); voice = null; } );

	/// <summary>The patch's LightIntensity (its kick, times 50, by closeness: the club spots' dimmer) at a step counted from the first made; 0 when it gives none.</summary>
	public float LightAt( long step ) => voice is { } v && light != 0 && step >= first ? v.WatchedAt( step - first ) : 0;

	/// <summary>FROSTBITE_GAME, else Steam's libraries.</summary>
	public static string FindGame()
	{
		const string folder = @"steamapps\common\Mirrors Edge Catalyst";
		static bool Is( string p ) => p is not null && File.Exists( Path.Combine( p, "Data", "layout.toc" ) );
		if ( Environment.GetEnvironmentVariable( "FROSTBITE_GAME" ) is { } set && Is( set ) ) return set;
		var steam = Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.ProgramFilesX86 ), "Steam" );
		var libraries = new List<string> { steam };
		var vdf = Path.Combine( steam, "steamapps", "libraryfolders.vdf" );
		if ( File.Exists( vdf ) ) libraries.AddRange( Regex.Matches( File.ReadAllText( vdf ), "\"path\"\\s+\"([^\"]+)\"" ).Select( m => m.Groups[1].Value.Replace( @"\\", @"\" ) ) );
		return libraries.Select( l => Path.Combine( l, folder ) ).FirstOrDefault( Is );
	}
}

/// <summary>The install on disk, as the probe reads it.</summary>
sealed class DiskFiles( string root ) : IGameFiles
{
	public bool FileExists( string path ) => File.Exists( Path.Combine( root, path ) );
	public Stream OpenRead( string path ) => new FileStream( Path.Combine( root, path ), FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess );
}
