using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// The mount's sound streams, used again and again. The engine names every <see cref="SoundStream"/> it makes
/// (sounds/CAudioStreamManaged&lt;n&gt;.vsnd) in its table of file names, which holds 65,535 names and never lets one go: past
/// that, making the next stream hangs the editor for good (seen 2026-12-22, after 7.9 hours, in tier0's
/// CCountedStringPool::FindStringHandle). So no sound makes a stream of its own: <see cref="Rent"/> gives one that is free, making it
/// only when none is, and <see cref="Return"/> takes it back. A stream given back plays out what it still holds unheard (the engine
/// has no way to empty one), rests a second (the engine mixes on a thread of its own) and is then free for the next sound.
/// </summary>
public static class FrostbiteStreams
{
	/// <summary>Streams made since the editor or the game started: each is a name in the engine's table for good.</summary>
	public static int Created { get; private set; }
	/// <summary>Free streams, ready for the next sound.</summary>
	public static int Free { get { lock ( gate ) return free.Values.Sum( s => s.Count ); } }
	/// <summary>Streams given back that still play out or rest.</summary>
	public static int Returning { get { lock ( gate ) return returning.Count; } }

	/// <summary>Free streams kept of one rate and channel count; more than that are taken apart (each one later made anew is a name).</summary>
	const int Keep = 96;
	/// <summary>How long a stream given back may take to play out before it is taken apart instead.</summary>
	const float GiveUp = 5;
	static readonly object gate = new();
	static readonly Dictionary<(int Rate, int Channels), Stack<SoundStream>> free = new();
	static readonly List<Given> returning = new();
	static float ticked = -1;

	sealed class Given { public SoundStream Stream; public SoundHandle Handle; public float Fade, From, Since, Empty = -1, Stopped = -1; public bool Finish, Drained, Tried; }

	/// <summary>A stream of this rate and channel count, with nothing in it and not playing.</summary>
	public static SoundStream Rent( int rate, int channels )
	{
		lock ( gate )
			if ( free.TryGetValue( (rate, channels), out var stack ) )
				while ( stack.Count > 0 ) if ( stack.Pop() is { } s && s.IsValid() ) return s;
		Created++;
		if ( Created is 10000 or 30000 or 50000 ) Log.Warning( $"Frostbite: {Created} sound streams made since the start; the engine holds 65,535 names in all" );
		return new SoundStream( rate, channels );
	}

	/// <summary>
	/// Gives a stream back with the sound that plays it (null when it never played). <paramref name="fade"/>: the sound fades out over that
	/// many seconds, as the engine's Stop does, and the rest plays out unheard. <paramref name="finish"/>: the sound has ended and plays
	/// what it still holds as it is, the engine's own reach (its latency) included.
	/// </summary>
	public static void Return( SoundStream stream, SoundHandle handle, float fade = 0.05f, bool finish = false )
	{
		if ( stream is null ) { if ( handle.IsValid() ) handle.Stop( fade ); return; }
		lock ( gate ) returning.Add( new Given { Stream = stream, Handle = handle, Fade = MathF.Max( fade, 0.001f ), From = handle.IsValid() ? handle.Volume : 0, Since = RealTime.Now, Finish = finish } );
	}

	/// <summary>Once a frame (any scene's systems may call it; the second call in a frame does nothing).</summary>
	public static void Tick()
	{
		float now = RealTime.Now; if ( now == ticked ) return; ticked = now;
		lock ( gate )
			for ( int i = returning.Count - 1; i >= 0; i-- )
			{
				var r = returning[i]; var s = r.Stream;
				if ( !s.IsValid() ) { returning.RemoveAt( i ); continue; }
				float age = now - r.Since;
				if ( r.Stopped < 0 )
				{
					bool live = r.Handle.IsValid() && !r.Handle.IsStopped; int queued = s.QueuedSampleCount;
					// what it still holds is played out unheard: nothing else empties a stream
					if ( !live && queued > 0 && !r.Tried ) { r.Tried = true; r.Handle = s.Play( 0 ); live = r.Handle.IsValid(); r.Finish = false; r.From = 0; }
					if ( live && !r.Finish ) r.Handle.Volume = r.From * MathF.Max( 0, 1 - age / r.Fade );
					if ( queued == 0 && r.Empty < 0 ) r.Empty = now;
					float hold = r.Finish ? MathF.Max( 0.1f, (float)s.LatencySamplesCount / Math.Max( 1, s.SampleRate ) ) : 0;
					r.Drained = r.Empty >= 0 && now - r.Empty >= hold && (r.Finish || age >= r.Fade);
					if ( r.Drained || age > GiveUp ) { if ( live ) r.Handle.Stop( 0 ); r.Stopped = now; }
					continue;
				}
				if ( now - r.Stopped < 1 ) continue;
				returning.RemoveAt( i );
				if ( !r.Drained || s.QueuedSampleCount > 0 ) { s.Dispose(); continue; }
				var kind = (s.SampleRate, s.Channels);
				if ( !free.TryGetValue( kind, out var stack ) ) free[kind] = stack = new Stack<SoundStream>();
				if ( stack.Count < Keep ) stack.Push( s ); else s.Dispose();
			}
	}
}

/// <summary>Ticks <see cref="FrostbiteStreams"/> once a frame.</summary>
public sealed class FrostbiteStreamsTick : GameObjectSystem<FrostbiteStreamsTick>
{
	public FrostbiteStreamsTick( Scene scene ) : base( scene ) => Listen( Stage.StartUpdate, -90, FrostbiteStreams.Tick, "Frostbite.Streams" );
}
