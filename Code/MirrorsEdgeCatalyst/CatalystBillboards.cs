using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The city's screens and the films on them (<see cref="BillboardChannels"/>). Each channel is one film for every screen that listens
/// to it, chosen by the district the player is in. It is decoded on other threads a few pictures ahead, in whichever of its five sizes
/// the nearest screen in view needs; out of view it goes on in the smallest. Where nothing plays a screen stays dark, as in the game.
/// Its sound comes out of the two nearest screens (<see cref="Voice"/>). The news is a programme of its own, one film after another,
/// which goes on where nobody watches.
/// </summary>
public sealed class CatalystBillboards : IDisposable
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	const int Ahead = 4, MostBytes = 12 << 20;   // pictures ready before they are due; sent to the graphics card in one frame
	const int MostJobs = 6;

	// one clock for pictures and sound, the same on every thread
	static readonly long began = System.Diagnostics.Stopwatch.GetTimestamp();
	static double Now => System.Diagnostics.Stopwatch.GetElapsedTime( began ).TotalSeconds;

	sealed class Screen
	{
		public ModelRenderer Renderer; public int Channel; public float Pixels;
		/// <summary>Square metres. The game measures it too: its own field for it is -1 on every screen.</summary>
		public float Size;
	}

	sealed class Picture { public uint[] Pixels; public int Width, Height; public double Due; }

	/// <summary>One size of a film on its way through the decoder. One job at a time works on it.</summary>
	sealed class Reel
	{
		public int Size; public Task Job; public bool Failed; public int Longest; public double Seconds;
		/// <summary>Milliseconds a picture takes, on average; of no meaning before a good number of them.</summary>
		public float Cost; public int Made;
		BillboardVideo video; Vp6Decoder decoder; int decoded = -1; long last = -1;   // last: the picture made, counted on through every loop
		readonly List<Picture> ready = new(); readonly List<Picture> spare = new();

		public int Ready { get { lock ( ready ) return ready.Count; } }
		public bool Working => Job is { IsCompleted: false };
		public double NextDue { get { lock ( ready ) return ready.Count > 0 ? ready[0].Due : double.MaxValue; } }

		/// <summary>The newest picture that is due; older ones are past. Give it back once it is sent.</summary>
		public Picture Take( double now )
		{
			lock ( ready )
			{
				Picture p = null;
				while ( ready.Count > 0 && ready[0].Due <= now ) { if ( p is not null ) spare.Add( p ); p = ready[0]; ready.RemoveAt( 0 ); }
				return p;
			}
		}
		public void GiveBack( Picture p ) { lock ( ready ) spare.Add( p ); }

		long At( double clock, bool loop ) { if ( !loop && clock >= video.Length ) return video.Frames - 1; long round = (long)(clock / video.Length); return round * video.Frames + video.FrameAt( clock - round * video.Length ); }
		double Time( long k ) => k / video.Frames * video.Length + video.StartOf( (int)(k % video.Frames) );

		/// <summary>Worker thread: a few more pictures, skipping those whose time has gone by.</summary>
		public void Work( FrostbiteFileSystem fs, ulong film, double start, bool loop, Action<float> took )
		{
			try
			{
				if ( video is null && (video = BillboardVideo.Open( fs, film )) is null ) { Failed = true; return; }
				(Longest, Seconds) = (Math.Max( video.Width, video.Height ), video.Length);
				for ( int n = 0; n < 3; n++ )
				{
					Picture p; lock ( ready ) { if ( ready.Count >= Ahead ) return; p = spare.Count > 0 ? spare[^1] : new(); if ( spare.Count > 0 ) spare.RemoveAt( spare.Count - 1 ); }
					long begun = System.Diagnostics.Stopwatch.GetTimestamp(); double clock = Math.Max( Now - start, 0 ); long next = last + 1;
					if ( last < 0 || Time( next ) < clock ) next = At( clock, loop );
					if ( !loop && next >= video.Frames || next == last ) { GiveBack( p ); return; }
					int frame = (int)(next % video.Frames), key = video.KeyOf( frame );
					if ( decoder is null || decoded > frame - 1 || decoded < key - 1 ) { decoder = new(); decoded = key - 1; }
					VideoFrame picture = null;
					for ( int i = decoded + 1; i <= frame; i++ ) { picture = video.Picture( i ) is { } data ? decoder.Decode( data.Data, data.Offset, data.Size ) : null; decoded = i; }
					last = next; if ( picture is null ) { GiveBack( p ); continue; }   // what was there stays
					if ( p.Pixels?.Length != picture.Width * picture.Height ) p.Pixels = new uint[picture.Width * picture.Height];
					(p.Width, p.Height, p.Due) = (picture.Width, picture.Height, start + Time( next )); picture.ToRgba( p.Pixels );
					lock ( ready ) ready.Add( p );
					float ms = (float)System.Diagnostics.Stopwatch.GetElapsedTime( begun ).TotalMilliseconds; took( ms );
					if ( Made++ > 3 ) Cost += (ms - Cost) * (Made < 12 ? 0.3f : 0.05f);   // the first ones include the way there from a key frame
				}
			}
			catch ( Exception ex ) { Failed = true; Log.Warning( $"Catalyst: billboard {video?.Name}: {ex.Message}" ); }
		}
	}

	/// <summary>A film being shown.</summary>
	sealed class Film
	{
		public BillboardFeed Feed; public Billboard Billboard; public double Start;
		public Reel Showing, Coming;   // coming: another size that takes over with its first picture
		public int Longest; public double Seconds; public double SmallerSince = -1; public bool Failed, Mute;
		public Texture Picture; public int Pictures; public Voice Voice; public SoundGraphVoice Trial; public double Asked;
		public int Largest;   // sizes before this one take the machine longer than they last
	}

	readonly FrostbiteFileSystem fs; readonly BillboardChannels channels; readonly DistrictMap map; readonly Scene scene;
	readonly List<Screen> screens = new(); readonly Dictionary<int, Film> films = new(); readonly List<(Texture Picture, double Until)> old = new(); readonly HashSet<string> silent = new();
	int district = -1; double think; float decode, spent;
	BillboardFeed news; double newsBegan, newsNext = -1;   // the film of the news programme that is on, since when, and when the next is due

	public CatalystBillboards( FrostbiteFileSystem fs, Scene scene, BillboardChannels channels, DistrictMap map )
	{
		(this.fs, this.scene, this.channels, this.map) = (fs, scene, channels, map); foreach ( var f in channels.Feeds ) Patch( f.Patch );   // read while the city loads
	}

	public void Add( ModelRenderer renderer, int channel )
	{
		var box = (renderer.Model?.Bounds.Size ?? Vector3.Zero) * renderer.WorldScale.Abs() / Metre; float least = MathF.Min( box.x, MathF.Min( box.y, box.z ) );
		// a speaker is told the screen's SIDE in metres, the square root of its area (the game: 1437e1bf0, Speaker1Size / Speaker2Size)
		float area = least > 0.001f ? box.x * box.y * box.z / least : MathF.Max( box.x * box.y, MathF.Max( box.y * box.z, box.x * box.z ) );
		screens.Add( new() { Renderer = renderer, Channel = channel, Size = MathF.Sqrt( area ) } );
	}

	/// <summary>The films have their sound.</summary>
	public bool Sound { get; set; } = true;

	public string Status => $"district {district}; {screens.Count} screens; a picture takes {decode:0.0} ms on other threads, the rest {spent:0.00} ms a frame; " + (films.Count == 0 ? "nothing plays" : string.Join( ", ", films.OrderBy( f => f.Key ).Select( f => $"{f.Key}: {f.Value.Feed.Billboard.Split( '/' )[^1]}{(f.Value.Picture is { } p ? $" {p.Width}x{p.Height}" : "")}{(f.Value.Voice is { } v ? $" heard {MathF.Max( v.Loud[0], v.Loud[1] ):0.00}" : "")}" ) ));

	public void Update()
	{
		if ( Application.IsHeadless || scene.Camera is not { } camera ) return;
		long begun = System.Diagnostics.Stopwatch.GetTimestamp(); double now = Now;
		for ( int i = old.Count - 1; i >= 0; i-- ) if ( now > old[i].Until ) { old[i].Picture.Dispose(); old.RemoveAt( i ); }
		if ( now >= think ) { think = now + 0.25; Think( camera, now ); }

		// pictures that are due go up, the one that has waited longest first
		int sent = 0;
		foreach ( var film in films.Values.OrderBy( f => Math.Min( f.Showing?.NextDue ?? double.MaxValue, f.Coming?.NextDue ?? double.MaxValue ) ) )
		{
			if ( film.Coming is { } coming && coming.NextDue <= now ) (film.Showing, film.Coming) = (coming, null);
			if ( sent >= MostBytes ) break;
			if ( film.Showing?.Take( now ) is not { } picture ) continue;
			Send( film, picture ); sent += picture.Width * picture.Height * 4; film.Showing.GiveBack( picture );
		}

		// work for whoever has the fewest ready
		int jobs = 0; List<(Film Film, Reel Reel)> due = null;
		foreach ( var film in films.Values ) foreach ( var reel in new[] { film.Showing, film.Coming } )
		{
			if ( reel is null ) continue;
			if ( reel.Failed ) { if ( reel == film.Coming ) film.Coming = null; else film.Failed = true; continue; }
			if ( reel.Working ) jobs++; else if ( reel.Ready < Ahead ) (due ??= new()).Add( (film, reel) );
		}
		if ( due is not null ) foreach ( var (film, reel) in due.OrderBy( d => d.Reel.Ready ) )
		{
			if ( jobs++ >= MostJobs ) break;
			ulong size = film.Billboard.Sizes[reel.Size]; double start = film.Start; bool loop = film.Feed.Loop;
			reel.Job = Background.Run( () => reel.Work( fs, size, start, loop, ms => decode += (ms - decode) * 0.1f ) );
		}

		// on the renderers, which carry it over whenever they make their object anew, as they do for a new model or material
		foreach ( var s in screens )
		{
			if ( !s.Renderer.IsValid() ) continue;
			var picture = films.TryGetValue( s.Channel, out var film ) ? film.Picture : null;
			s.Renderer.Attributes.Set( "FbLmsBound", picture is null ? 0f : 1f );
			if ( picture is not null ) s.Renderer.Attributes.Set( "FbLmsAlbedo", picture );
		}
		Hear( camera, now );
		spent += ((float)System.Diagnostics.Stopwatch.GetElapsedTime( begun ).TotalMilliseconds - spent) * 0.05f;
	}

	/// <summary>The district, the films that belong to it, and the size each is needed in.</summary>
	void Think( CameraComponent camera, double now )
	{
		screens.RemoveAll( s => !s.Renderer.IsValid() );
		var eye = camera.WorldPosition; district = map?.DistrictAt( new SysVec3( eye.y, eye.z, eye.x ) / Metre ) ?? 0;
		float half = MathF.Tan( Math.Clamp( camera.FieldOfView, 1, 170 ) * MathF.PI / 360 ), width = Math.Max( Sandbox.Screen.Width, 640 ), focal = width / (2 * half); var forward = camera.WorldRotation.Forward; float reach = MathF.Sqrt( 1 + 2 * half * half );
		foreach ( var s in screens )
		{
			var box = s.Renderer.Bounds; float radius = box.Size.Length / 2; var to = box.Center - eye; float far = to.Length;
			// out of sight: behind, or outside a cone around the whole picture
			bool seen = far < radius * 1.5f || Vector3.Dot( to, forward ) + radius * reach > far / reach;
			s.Pixels = seen ? MathF.Min( MathF.Max( box.Size.x, MathF.Max( box.Size.y, box.Size.z ) ) / MathF.Max( far - radius, Metre / 2 ) * focal, width ) : 0;
		}
		if ( newsNext < 0 ) newsNext = now + channels.NewsBegins;
		if ( news is { Loop: false } && now >= newsBegan + news.Seconds ) (news, newsNext) = (null, now);
		if ( news is null && now >= newsNext && channels.NewsAgain > 0 ) (news, newsBegan, newsNext) = (channels.NextNews( Random.Shared ), now, now + channels.NewsAgain);
		foreach ( var channel in screens.Select( s => s.Channel ).Concat( films.Keys ).Distinct().ToList() )
		{
			bool heard = news?.Channel == channel; var feed = !screens.Any( s => s.Channel == channel ) ? null : heard ? news : channels.On( channel, district ); var film = films.GetValueOrDefault( channel );
			if ( film?.Feed != feed || heard && film is not null && film.Start != newsBegan )
			{
				if ( film is not null ) { Retire( film.Picture ); film.Picture = null; Stop( film ); films.Remove( channel ); film = null; }
				if ( feed is null || silent.Contains( feed.Billboard ) ) continue;
				if ( Billboard.Read( fs, feed.Billboard ) is { } billboard ) films[channel] = film = new() { Feed = feed, Billboard = billboard, Start = heard ? newsBegan : now };
				else { silent.Add( feed.Billboard ); continue; }
			}
			if ( film is null || film.Failed ) continue;
			float pixels = 0; foreach ( var s in screens ) if ( s.Channel == channel ) pixels = MathF.Max( pixels, s.Pixels );
			if ( film.Showing is null ) { film.Showing = new() { Size = film.Billboard.Sizes.Count - 1 }; continue; }   // the smallest is there first
			if ( film.Longest == 0 && film.Showing.Longest > 0 ) (film.Longest, film.Seconds) = (film.Showing.Longest << film.Showing.Size, film.Showing.Seconds);
			if ( film.Longest == 0 || film.Coming is not null ) continue;
			if ( film.Showing is { Made: > 20, Cost: > 27 } slow && slow.Size == film.Largest && slow.Size < film.Billboard.Sizes.Count - 1 ) film.Largest++;   // a picture lasts 33
			int size = SizeFor( film, pixels, now ); if ( size != film.Showing.Size ) film.Coming = new() { Size = size };
		}
	}

	/// <summary>The smallest size that is sharp enough; a larger one at once, a smaller one only once it has been enough for a while.</summary>
	static int SizeFor( Film film, float pixels, double now )
	{
		int size = film.Largest, last = film.Billboard.Sizes.Count - 1;
		while ( size < last && (film.Longest >> size + 1) >= pixels * 0.8f ) size++;   // each is half of the one before
		if ( size <= film.Showing.Size || film.Showing.Size < film.Largest ) { film.SmallerSince = -1; return size; }
		if ( film.SmallerSince < 0 ) film.SmallerSince = now;
		if ( now - film.SmallerSince < 5 ) return film.Showing.Size;
		film.SmallerSince = -1; return size;
	}

	void Send( Film film, Picture picture )
	{
		if ( film.Picture is null || film.Picture.Width != picture.Width || film.Picture.Height != picture.Height )
		{
			Retire( film.Picture );
			film.Picture = Texture.Create( picture.Width, picture.Height, ImageFormat.RGBA8888 ).WithName( "catalyst_billboard" ).WithDynamicUsage().Finish();
		}
		film.Picture.Update<uint>( picture.Pixels ); film.Pictures++;
	}

	// ---- sound

	/// <summary>
	/// A film's sound. It belongs to the film, and comes out of the screens: its patch has two outputs, Speaker1 and Speaker2, whose places
	/// nothing in the data sets, and is told how large the screen is that each stands at. The game puts them at the two screens nearest
	/// to the camera (0x1437e2190) and tells each the side of its screen in metres. The rest is the patch's, which is played as it is
	/// (<see cref="SoundGraphVoice"/>), the recording handed to it as it goes:
	/// the advertisements' (linearmedia_dualmono_2speaker) is gone 15 metres from a screen of 6 metres a side and less, carries some fifty metres from one of
	/// 12 and more, and most fall to a tenth when looked away from. The news' (linearmediavip_dualmono_2speaker) is gone 20 metres from a small screen
	/// too, but a large one is heard across the city, six decibels down in a hundred metres, with a dull echo 0.18 seconds behind it.
	/// (Until 2026-12-25 the news went through the advertisements' patch, and all of it through the engine's occlusion: user report.)
	/// </summary>
	sealed class Voice
	{
		public Task<SoundReel> Wave; public SoundGraphVoice Sound; public SoundStream[] Streams; public SoundHandle[] Handles;
		public readonly Screen[] At = new Screen[2]; public readonly float[] Share = new float[2], Loud = new float[2]; public readonly double[] Rest = new double[2]; public readonly SoundObstruction[] Walls = [new(), new()];
		public long Cursor; public float Idle; public short[][] Rows; public readonly float[] Heard = new float[SoundGraphVoice.Step]; public int Got;
	}
	const float Quietest = 0.002f;
	/// <summary>A sound handed to the engine is heard this much later: what is ready ahead of it.</summary>
	const float Ready = 0.25f;
	/// <summary>What the engine leaves of a sound for its reverb when the distance is not its own to reckon (its ReverbTrim).</summary>
	const float EngineReverb = 0.2f;
	readonly Dictionary<string, SoundGraph> patches = new(); SoundShelf shelf; double heardAt;
	SoundGraph Patch( string name ) { if ( name is null ) return null; if ( !patches.TryGetValue( name, out var g ) ) patches[name] = g = SoundGraph.Read( fs, name ) is { } read && read.Outputs.Count( o => o.Called is "Speaker1" or "Speaker2" ) == 2 && read.Outputs.Count() == 2 ? read : null; return g; }
	static readonly uint[] Sizes = [SoundGraph.Id( "Speaker1Size" ), SoundGraph.Id( "Speaker2Size" )];

	/// <summary>
	/// Where a screen is heard from: the point of it nearest to the ear, and a little before that. From its middle 20 metres of board counted as
	/// distance, and the board itself as a wall in between: all of them were too quiet (user report 2026-12-17). Ours; the game takes the screen's own place.
	/// </summary>
	static Vector3 Face( Screen s, Vector3 ear ) { var at = s.Renderer.Bounds.ClosestPoint( ear ); var d = ear - at; return d.Length < 1 ? at : at + d.Normal * MathF.Min( 0.5f * Metre, d.Length / 2 ); }

	void Hear( CameraComponent camera, double now )
	{
		float passed = (float)Math.Clamp( now - heardAt, 0, 0.25 ); heardAt = now;
		var ear = scene.GetAllComponents<AudioListener>().FirstOrDefault()?.WorldPosition ?? camera.WorldPosition; float volume = Sound ? SoundLevels.Master : 0; var mix = scene.GetSystem<FrostbiteMix>()?.Window ?? new HdrWindow();
		Span<float> loud = stackalloc float[2];
		foreach ( var (channel, film) in films )
		{
			if ( film.Feed.Wave is null || film.Mute || volume <= 0 || Patch( film.Feed.Patch ) is not { } patch ) { Stop( film ); continue; }
			// the two nearest screens; one that stays among them keeps its speaker
			Screen a = null, b = null; float da = float.MaxValue, db = float.MaxValue;
			foreach ( var s in screens ) { if ( s.Channel != channel || !s.Renderer.IsValid() ) continue; float d = Face( s, ear ).DistanceSquared( ear ); if ( d < da ) (b, db, a, da) = (a, da, s, d); else if ( d < db ) (b, db) = (s, d); }
			if ( film.Voice is { } has && (has.At[0] == b && b is not null || has.At[1] == a) ) (a, b) = (b, a);

			// would it be heard: asked of a voice that is only reckoned, not played, four times a second
			if ( film.Voice is null )
			{
				if ( now < film.Asked ) continue; film.Asked = now + 0.25;
				film.Trial ??= new( patch, shelf ??= new( fs, Background.Run ), Random.Shared, apart: true );
				for ( int k = 0; k < 2; k++ ) { film.Trial.Spots[k].There = true; Tell( film.Trial, film.Feed, camera, ear, k, k == 0 ? a : b, 0 ); }
				film.Trial.Weigh( loud ); if ( MathF.Max( a is null ? 0 : loud[0], b is null ? 0 : loud[1] ) < Quietest * 2 ) continue;
				// several recordings of one length are its languages; the first is taken
				string wave = film.Feed.Wave; film.Voice = new() { Wave = Background.Run( () => SoundReel.Open( fs, wave, Background.Run ) ), Sound = new( patch, shelf, Random.Shared, apart: true ) { Window = mix, Level = 0.5f } }; film.Trial = null;   // half as loud and played twice as loud: with its echo on top it can be more than sixteen bits hold
			}
			if ( !Speak( film, film.Voice, a, b, camera, ear, passed, volume, mix, now ) ) Stop( film );
		}
	}

	/// <summary>What a voice is told of the screen one of its speakers stands at.</summary>
	static void Tell( SoundGraphVoice sound, BillboardFeed feed, CameraComponent camera, Vector3 ear, int k, Screen s, float walls )
	{
		// half the view's width: what the game counts the angle against is not traced
		sound.HalfView = Math.Clamp( camera.FieldOfView / 2, 10, 80 ); sound.Given[unchecked( (uint)BillboardChannels.Away )] = feed.LookAway; if ( s is null ) return; var spot = sound.Spots[k];
		sound.Given[Sizes[k]] = s.Size; spot.Metres = Face( s, ear ).Distance( ear ) / Metre; spot.Off = Vector3.GetAngle( camera.WorldRotation.Forward, s.Renderer.Bounds.Center - ear ); spot.Walls = walls;
	}

	bool Speak( Film film, Voice v, Screen a, Screen b, CameraComponent camera, Vector3 ear, float passed, float volume, HdrWindow mix, double now )
	{
		float most = 0;
		for ( int k = 0; k < 2; k++ )
		{
			// another screen: down, across, and up again once what was made for the last one has played out
			var s = k == 0 ? a : b; if ( s != v.At[k] && v.Share[k] <= 0 ) { v.At[k] = s; v.Sound.Spots[k].There = true; v.Walls[k].Forget(); v.Loud[k] = 0; v.Rest[k] = v.Streams is null ? 0 : now + Ready; }
			bool on = s is not null && s == v.At[k] && now >= v.Rest[k]; v.Share[k] = Math.Clamp( v.Share[k] + (on ? 3 : -3) * passed, 0, 1 );
			if ( v.At[k] is { } screen && screen.Renderer.IsValid() ) { v.Walls[k].Feel( scene, ear, Face( screen, ear ), now ); Tell( v.Sound, film.Feed, camera, ear, k, screen, v.Walls[k].Amount ); if ( s == screen ) most = MathF.Max( most, v.Loud[k] ); }
		}
		if ( !v.Wave.IsCompleted ) return true;
		if ( !v.Wave.IsCompletedSuccessfully || v.Wave.Result is not { Rate: SoundGraphVoice.Rate } wave ) { film.Mute = true; return false; }   // all of the game's are 48,000 a second
		if ( film.Seconds <= 0 ) return true;
		v.Idle = v.Rows is not null && most < Quietest ? v.Idle + passed : 0; if ( v.Idle > 2 ) return false;
		long round = Math.Max( (long)(film.Seconds * wave.Rate), 1 );
		if ( v.Streams is null ) { v.Streams = [FrostbiteStreams.Rent( wave.Rate, 1 ), FrostbiteStreams.Rent( wave.Rate, 1 )]; v.Handles = new SoundHandle[2]; v.Rows = [new short[SoundGraphVoice.Step], new short[SoundGraphVoice.Step]]; v.Cursor = (long)((now - film.Start) * wave.Rate); }

		// it keeps step with the film: where the film starts over, so does the sound, however long the recording is
		int queued = Math.Max( v.Streams[0].QueuedSampleCount, v.Streams[1].QueuedSampleCount ); long shown = (long)((now - film.Start) * wave.Rate);
		if ( queued == 0 || Math.Abs( v.Cursor - queued - shown ) > wave.Rate / 4 ) (v.Cursor, v.Got) = (shown + queued, 0);
		for ( int guard = 0; guard < 30; guard++ )
		{
			int room = (int)(wave.Rate * Ready) - v.Streams[0].QueuedSampleCount; foreach ( var s in v.Streams ) room = Math.Min( room, s.MaxWriteSampleCount ); if ( room < SoundGraphVoice.Step ) break;
			// a long recording is decoded a second ahead: what is not there yet comes a frame or two later
			while ( v.Got < SoundGraphVoice.Step )
			{
				long at = v.Cursor + v.Got, from = film.Feed.Loop ? (at % round + round) % round : at; int want = SoundGraphVoice.Step - v.Got; if ( film.Feed.Loop ) want = (int)Math.Min( want, round - from );
				int got = wave.Read( from, v.Heard.AsSpan( v.Got, want ), round ); if ( got == 0 ) break; v.Got += got;
			}
			if ( v.Got < SoundGraphVoice.Step ) break;
			v.Sound.Fed = v.Heard; v.Sound.Read( v.Rows, SoundGraphVoice.Step ); for ( int k = 0; k < 2; k++ ) v.Streams[k].WriteData( v.Rows[k] ); v.Cursor += SoundGraphVoice.Step; v.Got = 0;
		}
		v.Sound.Loudness( v.Loud );
		for ( int k = 0; k < 2; k++ )
		{
			if ( v.Handles[k] is null )
			{
				v.Handles[k] = v.Streams[k].Play( 0 ); if ( v.Handles[k] is not { } fresh ) return false;
				// distance, walls and echo are the patch's; the room it is in is the engine's, fed as much as the patch says
				fresh.DistanceAttenuation = false; fresh.Distance = 100000; fresh.AirAbsorption = false; fresh.DopplerScale = 0; fresh.OcclusionEnabled = false; fresh.ReverbEnabled = true;
			}
			var handle = v.Handles[k]; if ( !handle.IsValid() || handle.IsStopped ) return false; var spot = v.Sound.Spots[k];
			if ( v.At[k] is { } screen && screen.Renderer.IsValid() ) handle.Position = Face( screen, ear ); else handle.Position = ear;
			// under the window's bottom nothing is heard
			handle.SpacialBlend = Math.Clamp( handle.Position.Distance( ear ) / Metre / 2, 0, 1 ); handle.Reverb = spot.Output.ReverbSend( spot.Metres ) / EngineReverb; handle.Volume = mix.Within( mix.Top + spot.Output.Fade( spot.Metres ) ) ? v.Share[k] * volume * 2 : 0;
		}
		return true;
	}

	void Stop( Film film )
	{
		if ( film.Voice is not { } v ) return; film.Voice = null;
		if ( v.Streams is null ) { if ( v.Handles is not null ) foreach ( var h in v.Handles ) h?.Stop( 0.05f ); return; }
		for ( int c = 0; c < v.Streams.Length; c++ ) FrostbiteStreams.Return( v.Streams[c], v.Handles is { } hs && c < hs.Length ? hs[c] : null );
		v.Streams = null; v.Handles = null;
	}

	/// <summary>Switched off: every screen dark and silent.</summary>
	public void Dark()
	{
		if ( films.Count == 0 ) return;
		foreach ( var s in screens ) if ( s.Renderer.IsValid() ) s.Renderer.Attributes.Set( "FbLmsBound", 0f );
		foreach ( var f in films.Values ) { Stop( f ); Retire( f.Picture ); } films.Clear();
	}

	/// <summary>Frames already on their way may still draw with it.</summary>
	void Retire( Texture picture ) { if ( picture is not null ) old.Add( (picture, Now + 1) ); }

	public void Dispose()
	{
		Dark();
		// the last frame may still be using these: let go, and they go when nothing holds them
		old.Clear(); screens.Clear();
	}
}
