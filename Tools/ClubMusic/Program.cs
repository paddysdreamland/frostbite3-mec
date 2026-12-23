using System.Diagnostics;
using System.Globalization;
using System.Windows.Forms;

namespace ClubMusic;

static class Program
{
	/// <summary>
	/// No arguments: the window. <c>--test seconds metres report.txt [out.wav]</c>: makes that much of the club as the window would play it
	/// at the mount's level (no audio device), and writes how long it took, the peaks, and the light.
	/// </summary>
	[STAThread]
	static int Main( string[] args )
	{
		if ( args.Length >= 4 && args[0] == "--test" ) return Test( float.Parse( args[1], CultureInfo.InvariantCulture ), float.Parse( args[2], CultureInfo.InvariantCulture ), args[3], args.Length > 4 ? args[4] : null );
		if ( args.Length >= 2 && args[0] == "--test-edits" ) return TestEdits( args[1] );
		Application.SetHighDpiMode( HighDpiMode.PerMonitorV2 );
		Application.EnableVisualStyles();
		Application.SetCompatibleTextRenderingDefault( false );
		Application.Run( new ClubWindow() );
		return 0;
	}

	/// <summary>
	/// The editor's promises, checked on 20 s runs with the same random numbers: muting, soloing and bypassing leave the patch's logic alone
	/// (its light, step for step, as untouched), a change made mid-play leaves what came before it alone, a number changes what it should,
	/// and with every change taken back the sound is the untouched one, sample for sample.
	/// </summary>
	static int TestEdits( string report )
	{
		using var w = new StreamWriter( report );
		try
		{
			var club = ClubSound.Open( ClubSound.FindGame(), _ => { } ); var edits = new PatchEdits( club.Graph, club.Name );
			w.WriteLine( $"{edits.Units.Count( u => u.Makes )} sounds, {edits.Units.Count( u => !u.Makes )} effects, {edits.Numbers.Count} numbers, {edits.Numbers.Count( n => !n.Read )} never read" );
			foreach ( var u in edits.Units ) w.WriteLine( $"  {(u.Makes ? "sound " : "effect")} {u.Key,-6} voice {u.Voice,2}  {u.Node,-28} {u.Plays}" );
			w.WriteLine( "never read: " + string.Join( ", ", edits.Numbers.Where( n => !n.Read ).Select( n => n.Name ).Distinct().Order() ) );
			w.WriteLine( "read: " + string.Join( ", ", edits.Numbers.Where( n => n.Read ).Select( n => n.Name.Split( '[' )[0] ).Distinct().Order() ) );

			const int steps = 2000;
			(float[] Sound, float[] Light) Run( Action<PatchEdits> setup, int at = -1, Action<PatchEdits> then = null )
			{
				edits.Clear(); setup?.Invoke( edits ); club.Do( edits.Snapshot() ); club.Restart( 7 );
				var sound = new float[steps * ClubSound.Step]; var light = new float[steps]; var step = new float[ClubSound.Step];
				for ( int s = 0; s < steps; s++ )
				{
					if ( s == at ) { then( edits ); club.Do( edits.Snapshot() ); }
					club.Make( step, step.Length ); step.CopyTo( sound, s * ClubSound.Step ); light[s] = club.LightAt( club.Made - 1 );
				}
				return (sound, light);
			}
			static int Differs( float[] a, float[] b ) { for ( int i = 0; i < a.Length; i++ ) if ( a[i] != b[i] ) return i; return -1; }
			static float Rms( float[] a ) => MathF.Sqrt( a.Sum( x => x * x ) / a.Length );
			static int Beats( float[] light ) { int n = 0; for ( int i = 1; i < light.Length; i++ ) if ( light[i] >= 20 && light[i - 1] < 20 ) n++; return n; }
			int failed = 0;
			void Check( string what, bool ok, string detail = "" ) { w.WriteLine( $"{(ok ? "ok  " : "FAIL")}  {what}{(detail.Length > 0 ? "   (" + detail + ")" : "")}" ); if ( !ok ) failed++; }

			var kick = edits.Units.First( u => u.Plays.EndsWith( "kick" ) ).Key;
			var interval = edits.Numbers.First( n => n.Node.StartsWith( "EventSequencer" ) && n.Name == "Interval" );
			var a = Run( null ); var again = Run( null );
			Check( "the same seed makes the same sound", Differs( a.Sound, again.Sound ) < 0 && Differs( a.Light, again.Light ) < 0 );

			var muted = Run( e => e.Off.Add( kick ) );
			Check( "kick muted: the logic as untouched", Differs( a.Light, muted.Light ) < 0, $"light beats {Beats( a.Light )} / {Beats( muted.Light )}" );
			Check( "kick muted: the sound changes", Differs( a.Sound, muted.Sound ) >= 0, $"rms {Rms( a.Sound ):0.000} -> {Rms( muted.Sound ):0.000}" );

			var mid = Run( null, 500, e => e.Off.Add( kick ) ); int first = Differs( a.Sound, mid.Sound );
			Check( "kick muted at 5 s: nothing before 5 s changes", first < 0 || first >= 500 * ClubSound.Step, $"first difference at {(first < 0 ? "none" : $"{first / (float)ClubSound.Rate:0.00} s")}" );
			Check( "kick muted at 5 s: the logic as untouched", Differs( a.Light, mid.Light ) < 0 );

			var solo = Run( e => e.Solo.Add( kick ) );
			Check( "kick soloed: the logic as untouched", Differs( a.Light, solo.Light ) < 0, $"rms {Rms( solo.Sound ):0.000}" );

			var dry = Run( e => { foreach ( var u in e.Units.Where( u => !u.Makes ) ) e.Off.Add( u.Key ); } );
			Check( "every effect bypassed: the logic as untouched", Differs( a.Light, dry.Light ) < 0, $"rms {Rms( dry.Sound ):0.000}" );

			var slow = Run( e => e.Set( interval, interval.Original * 2 ) );
			Check( "sequencer Interval doubled: half the beats", Math.Abs( Beats( slow.Light ) * 2 - Beats( a.Light ) ) <= 2, $"light beats {Beats( a.Light )} -> {Beats( slow.Light )}" );

			var back = Run( null );
			Check( "every change taken back: the untouched sound, sample for sample", Differs( a.Sound, back.Sound ) < 0 && Differs( a.Light, back.Light ) < 0 );

			var file = Path.Combine( Path.GetDirectoryName( Path.GetFullPath( report ) ), "club changes test.json" );
			edits.Clear(); edits.Off.Add( kick ); edits.Solo.Add( kick ); edits.Set( interval, 0.25f ); edits.Save( file );
			edits.Clear(); int unknown = edits.Load( file );
			Check( "saved and loaded", unknown == 0 && edits.Off.Contains( kick ) && edits.Solo.Contains( kick ) && edits.Values.GetValueOrDefault( interval.Key ) == 0.25f, File.ReadAllText( file ).Replace( Environment.NewLine, " " ) );

			w.WriteLine( failed == 0 ? "all passed" : $"{failed} failed" );
			return failed == 0 ? 0 : 1;
		}
		catch ( Exception x ) { w.WriteLine( x.ToString() ); return 1; }
	}

	static int Test( float seconds, float metres, string report, string wav )
	{
		using var w = new StreamWriter( report );
		try
		{
			var sw = Stopwatch.StartNew();
			var game = ClubSound.FindGame() ?? throw new InvalidOperationException( "install not found" );
			var club = ClubSound.Open( game, s => w.WriteLine( $"{sw.ElapsedMilliseconds,6} ms  {s}" ) ); club.Distance = metres; club.Restart( 7 );   // the same random numbers every time: renders compare
			w.WriteLine( $"{sw.ElapsedMilliseconds,6} ms  opened {club.Name} from {game}" );
			var stream = new ClubStream( club ) { Volume = 1 };
			var bytes = new byte[ClubSound.Rate / 10 * 4]; var all = new MemoryStream(); var peaks = new List<int>(); var lights = new List<float>(); int peak = 0, clipped = 0; long made = 0;
			sw.Restart();
			while ( made < seconds * ClubSound.Rate )
			{
				int got = stream.Read( bytes, 0, bytes.Length ); all.Write( bytes, 0, got );
				for ( int i = 0; i < got; i += 4 ) { int s = Math.Abs( (int)BitConverter.ToInt16( bytes, i ) ); peak = Math.Max( peak, s ); if ( s >= 32767 ) clipped++; }
				made += got / 4; lights.Add( club.LightAt( club.Made - 1 ) );
				if ( made % ClubSound.Rate == 0 ) { peaks.Add( peak ); peak = 0; }
			}
			double took = sw.Elapsed.TotalSeconds;
			w.WriteLine( $"made {seconds} s at {metres} m in {took:0.00} s ({seconds / took:0.0}x real time)" );
			w.WriteLine( $"peak per second at the mount's level (32767 = full scale): {string.Join( " ", peaks )}" );
			w.WriteLine( $"samples at full scale: {clipped}" );
			w.WriteLine( $"light per 0.1 s, first 80: {string.Join( " ", lights.Take( 80 ).Select( l => l.ToString( "0", CultureInfo.InvariantCulture ) ) )}" );
			if ( wav is not null )
			{
				using var o = new BinaryWriter( File.Create( wav ) ); int n = (int)all.Length;
				o.Write( "RIFF"u8 ); o.Write( 36 + n ); o.Write( "WAVEfmt "u8 ); o.Write( 16 ); o.Write( (short)1 ); o.Write( (short)2 ); o.Write( ClubSound.Rate ); o.Write( ClubSound.Rate * 4 ); o.Write( (short)4 ); o.Write( (short)16 ); o.Write( "data"u8 ); o.Write( n ); o.Write( all.GetBuffer(), 0, n );
			}
			return 0;
		}
		catch ( Exception x ) { w.WriteLine( x.ToString() ); return 1; }
	}
}
