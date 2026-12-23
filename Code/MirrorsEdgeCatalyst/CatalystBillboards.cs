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
/// Its sound comes out of the two nearest screens (<see cref="Voice"/>).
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
		public Texture Picture; public int Pictures; public Voice Voice;
		public int Largest;   // sizes before this one take the machine longer than they last
	}

	readonly FrostbiteFileSystem fs; readonly BillboardChannels channels; readonly DistrictMap map; readonly Scene scene;
	readonly List<Screen> screens = new(); readonly Dictionary<int, Film> films = new(); readonly List<(Texture Picture, double Until)> old = new(); readonly HashSet<string> silent = new();
	int district = -1; double think; float decode, spent;

	public CatalystBillboards( FrostbiteFileSystem fs, Scene scene, BillboardChannels channels, DistrictMap map ) => (this.fs, this.scene, this.channels, this.map) = (fs, scene, channels, map);

	public void Add( ModelRenderer renderer, int channel )
	{
		var box = (renderer.Model?.Bounds.Size ?? Vector3.Zero) * renderer.WorldScale.Abs() / Metre; float least = MathF.Min( box.x, MathF.Min( box.y, box.z ) );
		// a speaker is told the screen's SIDE in metres, the square root of its area (the game: 1437e1bf0, Speaker1Size / Speaker2Size)
		float area = least > 0.001f ? box.x * box.y * box.z / least : MathF.Max( box.x * box.y, MathF.Max( box.y * box.z, box.x * box.z ) );
		screens.Add( new() { Renderer = renderer, Channel = channel, Size = MathF.Sqrt( area ) } );
	}

	/// <summary>The films have their sound.</summary>
	public bool Sound { get; set; } = true;

	public string Status => $"district {district}; {screens.Count} screens; a picture takes {decode:0.0} ms on other threads, the rest {spent:0.00} ms a frame; " + (films.Count == 0 ? "nothing plays" : string.Join( ", ", films.OrderBy( f => f.Key ).Select( f => $"{f.Key}: {f.Value.Feed.Billboard.Split( '/' )[^1]}{(f.Value.Picture is { } p ? $" {p.Width}x{p.Height}" : "")}{(f.Value.Voice is { } v ? $" heard {v.Loud:0.00}" : "")}" ) ));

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
		foreach ( var channel in screens.Select( s => s.Channel ).Concat( films.Keys ).Distinct().ToList() )
		{
			var feed = screens.Any( s => s.Channel == channel ) ? channels.On( channel, district ) : null; var film = films.GetValueOrDefault( channel );
			if ( film?.Feed != feed )
			{
				if ( film is not null ) { Retire( film.Picture ); film.Picture = null; Stop( film ); films.Remove( channel ); film = null; }
				if ( feed is null || silent.Contains( feed.Billboard ) ) continue;
				if ( Billboard.Read( fs, feed.Billboard ) is { } billboard ) films[channel] = film = new() { Feed = feed, Billboard = billboard, Start = now };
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
	/// A film's sound. It belongs to the film, and comes out of the screens: its patch linearmedia_dualmono_2speaker has two outputs,
	/// Speaker1 and Speaker2, whose places nothing in the data sets, and is told the size of the screen each stands at. So the engine
	/// puts them there, and every feed says it has two (NumSpeakers); that it takes the two nearest screens is our reading.
	/// Small screens, 6 metres a side and less (36 square metres), lose their bass and half their loudness and are gone 15 metres off;
	/// from 12 metres a side (144 square metres) on they carry 100 metres. Looked away from, most fall to a tenth.
	/// </summary>
	sealed class Voice
	{
		public Task<SoundSamples> Wave; public SoundStream[] Streams; public SoundHandle[] Handles;
		public readonly Screen[] At = new Screen[2]; public readonly float[] Gain = new float[2], Look = [1, 1]; public readonly float[] P = new float[2], Q = new float[2];
		public long Cursor; public float Idle; public short[] Row;
		public float Loud => MathF.Max( Gain[0], Gain[1] );
	}
	const float Quietest = 0.002f;
	/// <summary>
	/// The patch's first output, for how loud a speaker is: EnableHdr off (2026-12-22), so the game's mix plays it as its Gain and its fade say,
	/// the fade read from its MinDistance, 10 metres, on. (Before, ours: 70 dB against a level of 60 for the ambience's, times the ambience's volume.)
	/// </summary>
	SoundGraph.Part speaker; float speakerLoudness; bool speakerRead;
	SoundGraph.Part Speaker { get { if ( !speakerRead ) { speakerRead = true; var g = SoundGraph.Read( fs, "me_sound/world/shared/linearmedia_dualmono_2speaker" ); (speaker, speakerLoudness) = (g?.Outputs.FirstOrDefault(), g?.Loudness ?? 0); } return speaker; } }
	double heardAt;

	/// <summary>
	/// Where a screen is heard from: the point of it nearest to the ear, and a little before that. From its middle the walls rule
	/// counted the board's own box as a wall in between, and 20 metres of board as distance: all of them were too quiet (user report 2026-12-17).
	/// </summary>
	static Vector3 Face( Screen s, Vector3 ear ) { var at = s.Renderer.Bounds.ClosestPoint( ear ); var d = ear - at; return d.Length < 1 ? at : at + d.Normal * MathF.Min( 0.5f * Metre, d.Length / 2 ); }

	static float Scale( float x, float from, float to, float a, float b ) => a + (b - a) * Math.Clamp( (x - from) / (to - from), 0, 1 );

	void Hear( CameraComponent camera, double now )
	{
		float passed = (float)Math.Clamp( now - heardAt, 0, 0.25 ); heardAt = now;
		var ear = scene.GetAllComponents<AudioListener>().FirstOrDefault()?.WorldPosition ?? camera.WorldPosition; float volume = Sound ? SoundLevels.Master : 0; var mix = scene.GetSystem<FrostbiteMix>()?.Window ?? new HdrWindow();
		foreach ( var (channel, film) in films )
		{
			if ( film.Feed.Wave is null || film.Mute || volume <= 0 ) { Stop( film ); continue; }
			// the two nearest screens; one that stays among them keeps its speaker
			Screen a = null, b = null; float da = float.MaxValue, db = float.MaxValue;
			foreach ( var s in screens ) { if ( s.Channel != channel || !s.Renderer.IsValid() ) continue; float d = Face( s, ear ).DistanceSquared( ear ); if ( d < da ) (b, db, a, da) = (a, da, s, d); else if ( d < db ) (b, db) = (s, d); }
			if ( film.Voice is { } has && (has.At[0] == b && b is not null || has.At[1] == a) ) (a, b) = (b, a);

			Span<float> wanted = stackalloc float[2];
			for ( int k = 0; k < 2; k++ )
			{
				var s = k == 0 ? a : b; if ( s is null ) continue;
				var to = s.Renderer.Bounds.Center - ear; float metres = Face( s, ear ).Distance( ear ) / Metre, large = Scale( s.Size, 6, 12, 0, 1 ); if ( metres > 99 ) continue;
				// 1 in the middle of the view, 0 from its edge on: what ListenerFovRelativeAngle counts is a guess
				float angle = 1 - Vector3.GetAngle( camera.WorldRotation.Forward, to ) / Math.Clamp( camera.FieldOfView / 2, 10, 80 ), look = Scale( angle, 0, 0.2f, 1 - 0.9f * film.Feed.LookAway, 1 );
				if ( film.Voice is { } v ) look = v.Look[k] += Math.Clamp( look - v.Look[k], -0.2f * passed, passed );
				// the game's mix: an output with EnableHdr is placed in the HDR window (not this patch's); under the window's bottom nothing is heard
				float gain = 0;
				if ( Speaker is { } out1 )
				{
					float fade = out1.Fade( metres ), level = out1.Hdr ? MathF.Max( 0, speakerLoudness + out1.Gain ) + fade : mix.Top + fade;
					gain = !mix.Within( level ) ? 0 : out1.Hdr ? mix.Gain( level, false ) : MathF.Pow( 10, (out1.Gain + fade) / 20 );
				}
				wanted[k] = gain * (0.5f + 0.5f * large) * Scale( metres, 2, 15, 1, large ) * look;
			}
			if ( film.Voice is null )
			{
				if ( MathF.Max( wanted[0], wanted[1] ) < Quietest * 2 ) continue;
				// several recordings of one length are its languages; the first is taken
				string wave = film.Feed.Wave; film.Voice = new() { Wave = Background.Run( () => Sounds.Open( fs, wave )?.Read( 0 ) ) };
			}
			if ( !Speak( film, film.Voice, a, b, wanted, ear, passed, volume, now ) ) Stop( film );
		}
	}

	bool Speak( Film film, Voice v, Screen a, Screen b, ReadOnlySpan<float> wanted, Vector3 ear, float passed, float volume, double now )
	{
		for ( int k = 0; k < 2; k++ )
		{
			var s = k == 0 ? a : b; float to = s == v.At[k] ? wanted[k] : 0;   // another screen: down, across, and up again
			v.Gain[k] += Math.Clamp( to - v.Gain[k], -3 * passed, 3 * passed ); if ( s != v.At[k] && v.Gain[k] < Quietest ) v.At[k] = s;
		}
		v.Idle = v.Loud < Quietest && MathF.Max( wanted[0], wanted[1] ) < Quietest ? v.Idle + passed : 0; if ( v.Idle > 2 ) return false;
		if ( !v.Wave.IsCompleted ) return true;
		if ( !v.Wave.IsCompletedSuccessfully || v.Wave.Result is not { Data.Length: > 0, Rate: > 0 } wave ) { film.Mute = true; return false; }
		if ( film.Seconds <= 0 ) return true;
		int frames = wave.Data.Length / wave.Channels; long round = Math.Max( (long)(film.Seconds * wave.Rate), 1 );
		if ( v.Streams is null ) { v.Streams = [FrostbiteStreams.Rent( wave.Rate, 1 ), FrostbiteStreams.Rent( wave.Rate, 1 )]; v.Handles = new SoundHandle[2]; v.Row = new short[wave.Rate / 8]; v.Cursor = (long)((now - film.Start) * wave.Rate); }

		// it keeps step with the film: where the film starts over, so does the sound, however long the recording is
		int queued = Math.Max( v.Streams[0].QueuedSampleCount, v.Streams[1].QueuedSampleCount ); long shown = (long)((now - film.Start) * wave.Rate);
		if ( Math.Abs( v.Cursor - queued - shown ) > wave.Rate / 4 ) v.Cursor = shown + queued;
		for ( int guard = 0; guard < 6; guard++ )
		{
			int count = wave.Rate / 4 - v.Streams[0].QueuedSampleCount; foreach ( var s in v.Streams ) count = Math.Min( count, s.MaxWriteSampleCount );
			count = Math.Min( count, v.Row.Length ); if ( count < 256 ) break;
			for ( int k = 0; k < 2; k++ )
			{
				// what is missing of the bass on a small screen: second order, no resonance, up to 200 hertz
				float cut = Scale( v.At[k]?.Size ?? 12, 6, 12, 200, 0 ), w = 2 * MathF.PI * cut / wave.Rate, c = MathF.Cos( w ), alpha = MathF.Sin( w ) / MathF.Sqrt( 2 ), a0 = 1 + alpha;
				float b0 = (1 + c) / 2 / a0, b1 = -(1 + c) / a0, a1 = -2 * c / a0, a2 = (1 - alpha) / a0, p = v.P[k], q = v.Q[k];
				for ( int i = 0; i < count; i++ )
				{
					long at = v.Cursor + i; if ( film.Feed.Loop ) at %= round; float x = 0;
					if ( at >= 0 && at < frames ) { for ( int ch = 0; ch < wave.Channels; ch++ ) x += wave.Data[at * wave.Channels + ch]; x /= wave.Channels; }
					if ( cut > 1 ) { float y = b0 * x + p; p = b1 * x - a1 * y + q; q = b0 * x - a2 * y; x = y; }
					v.Row[i] = (short)Math.Clamp( x, -32768, 32767 );
				}
				(v.P[k], v.Q[k]) = (p, q); v.Streams[k].WriteData( v.Row.AsSpan( 0, count ) );
			}
			v.Cursor += count;
		}
		for ( int k = 0; k < 2; k++ )
		{
			if ( v.Handles[k] is null )
			{
				v.Handles[k] = v.Streams[k].Play( 0 ); if ( v.Handles[k] is not { } fresh ) return false;
				fresh.DistanceAttenuation = false; fresh.ReverbEnabled = false; fresh.AirAbsorption = false; fresh.DopplerScale = 0; fresh.OcclusionEnabled = true;   // HFDampingObstruction
			}
			var handle = v.Handles[k]; if ( !handle.IsValid() || handle.IsStopped ) return false;
			if ( v.At[k] is { } screen && screen.Renderer.IsValid() ) handle.Position = Face( screen, ear ); else handle.Position = ear;
			handle.SpacialBlend = Math.Clamp( handle.Position.Distance( ear ) / Metre / 2, 0, 1 ); handle.Volume = MathF.Min( v.Gain[k], 4 ) * volume;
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
