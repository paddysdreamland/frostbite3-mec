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
/// Sounds that go along with something: drones and boats, the noise of the nearest roads and the murmur of the nearest pavements
/// (<see cref="MoverTracker"/>), and the monorails (<see cref="MovingSound"/>). The game's own patches decide how they sound as
/// things come and go (<see cref="SoundGraph"/>), on another thread. They are as loud as mec_ambience_volume has it.
/// </summary>
sealed class CatalystMoverSounds : IDisposable
{
	const float Metre = MeshSetModelLoader.MetresToUnits, Quietest = 0.002f;
	/// <summary>
	/// Metres another drone or boat has to be nearer by to take a place over, so that two alike do not swap all the time. The data has
	/// MembersStickyDistance for this, 50 for drones and 10 for boats, but not what exactly it does. LinesStickyDistance, 2, is taken as just that.
	/// </summary>
	const float StickyMember = 5, StickyLine = 2;

	sealed class Voice
	{
		public object Key; public SoundGraph Patch; public SoundGraphVoice Sound; public SoundStream[] Streams; public SoundHandle[] Handles;
		/// <summary>Where it is now; null: gone.</summary>
		public Func<SysVec3, SysVec3?> Where; public Func<float> Speed; public Func<float> Amount; public Action<uint, SysVec3> Says;
		public SysVec3 At; public float Far = -1, Share, Idle; public bool Going, Placed; public short[][] Made; public int Count;
		/// <summary>How far before itself, towards the ear, it is heard from, metres: a train is not behind its own walls.</summary>
		public float Before, Level = 1; public Action<SoundGraphVoice> Give;
		/// <summary>Samples written to its streams so far.</summary>
		public long Written;
		/// <summary>Its scope does not let it be heard just now (<see cref="SoundScope"/>); how much of it is heard, gliding; when it began.</summary>
		public bool Silenced; public float Heard = 1, Below; public long Born;
		public int Queued { get { int q = int.MaxValue; foreach ( var s in Streams ) q = Math.Min( q, s.QueuedSampleCount ); return q; } }
		public int Room { get { int q = int.MaxValue; foreach ( var s in Streams ) q = Math.Min( q, s.MaxWriteSampleCount ); return q; } }
	}

	/// <summary>A tracker with who is heard for it.</summary>
	sealed class Follower { public MoverTracker Tracker; public Voice[] Members, Lines; public (SysVec3 A, SysVec3 B)[] Ways; }
	sealed class Ride { public MovingSound Sound; public string Bundle; public Voice Voice; public float Was = -1; }
	/// <summary>A speaker or a blimp (<see cref="Announcer"/>). Its gate starts open; the player coming in opens it, leaving shuts it.</summary>
	sealed class Speaker { public Announcer Says; public string Bundle; public bool Open = true, Inside; public Voice Hum; }

	readonly List<Follower> followers; readonly List<Ride> rides = new(); readonly List<Voice> voices = new();
	readonly List<Speaker> speakers = new(); readonly Dictionary<string, float> periods, clocks = new( StringComparer.OrdinalIgnoreCase );
	readonly SoundShelf shelf; readonly Random random = new(); float look; Task job;
	/// <summary>The game's mix its voices play in (FrostbiteMix): how loud they are is the HDR window's, with the outdoor groups' decibels as their mix group's gain.</summary>
	public Frostbite3.Base.FrostbiteMix Mix;

	/// <param name="periods">how often each channel the speakers wait for ticks, seconds (<see cref="Announcer.Periods"/>)</param>
	public CatalystMoverSounds( FrostbiteFileSystem fs, List<MoverTracker> trackers, List<CrowdFlow> flows, Dictionary<string, float> periods = null )
	{
		this.periods = periods ?? new();
		shelf = new( fs, Background.Run ); windPatch = SoundGraph.Read( fs, "me_sound/world/shared/wind/altitude_wind" );
		followers = trackers.Select( t => new Follower
		{
			Tracker = t, Members = new Voice[t.Members.Count], Lines = new Voice[t.Lines.Count],
			Ways = t.Lines.Count == 0 ? [] : flows.Where( f => f.Enabled && Named( f.Crowd, t.Swarm ) ).SelectMany( f => f.Nodes.SelectMany( n => n.Next.Select( to => (n.Position, f.Nodes[to.To].Position) ) ) ).Distinct().ToArray(),
		} ).ToList();
	}

	static bool Named( string crowd, string swarm ) => crowd[(crowd.LastIndexOf( '/' ) + 1)..].Equals( swarm, StringComparison.OrdinalIgnoreCase );

	public string Status => string.Join( ", ", voices.Where( v => v.Placed && v.Share > 0 && !v.Silenced && Loudness( v ) >= Quietest ).OrderBy( v => v.Far ).Select( v => $"{v.Patch.Name} {v.Far:0} m" ) ) is { Length: > 0 } s ? s : "none near";

	/// <summary>The sounds of a zone's timelines, and their leaving with it.</summary>
	public void Add( string bundle, IEnumerable<MovingSound> sounds ) { foreach ( var s in sounds ) if ( s.Start is not null ) rides.Add( new() { Sound = s, Bundle = bundle } ); }
	public void Unload( string bundle )
	{
		foreach ( var r in rides.Where( r => r.Bundle == bundle ) ) if ( r.Voice is { } v ) v.Going = true; rides.RemoveAll( r => r.Bundle == bundle );
		foreach ( var k in speakers.Where( k => k.Bundle == bundle ) ) { if ( k.Hum is { } h ) h.Going = true; playingFor.Remove( k.Says ); } speakers.RemoveAll( k => k.Bundle == bundle );
	}

	/// <summary>A zone's speakers and blimps.</summary>
	public void Add( string bundle, IEnumerable<Announcer> found ) { foreach ( var a in found ) if ( a.Channel is null ? a.Hum is not null : periods.ContainsKey( a.Channel ) ) { var k = new Speaker { Says = a, Bundle = bundle }; speakers.Add( k ); playingFor[a] = k; } }

	/// <summary>The time of day, seconds; below 0 when not known. Some triggers are on only at some hours (the club's).</summary>
	public float Clock = -1;

	/// <summary>
	/// What a speaker's sound gives out now (the club's LightIntensity): the value of the step being heard, the streams' queue behind what is
	/// made. Null while it is not playing.
	/// </summary>
	public float? Beat( Announcer a, uint output )
	{
		if ( output == 0 || !playingFor.TryGetValue( a, out var k ) || k.Hum is not { Streams: not null, Going: false } v || v.Sound.Watch != output ) return null;
		long heard = Math.Max( 0, v.Written - v.Queued ) / SoundGraphVoice.Step; return v.Sound.WatchedAt( heard );
	}
	readonly Dictionary<Announcer, Speaker> playingFor = new();

	/// <summary>Announcements going on now, for the status line.</summary>
	public int Speaking => voices.Count( v => v.Key is Announcer );

	/// <param name="members">everybody who is there, and their swarm</param>
	/// <param name="roof">what a roof takes from the outdoors, decibels, and above which frequency nothing is left of it</param>
	/// <param name="crowds">whether the vehicles and people are to be heard; the trains are in any case</param>
	/// <param name="looks">where the listener looks, and half the view's width in degrees</param>
	public void Update( IEnumerable<(string Crowd, CrowdSimulation.Member Member)> members, Vector3 ear, float delta, (float Decibels, float Cut, float Enclosed) roof, bool crowds, Vector3 looks = default, float halfView = 45 )
	{
		(facing, this.halfView) = (looks.IsNearZeroLength ? SysVec3.Zero : SysVec3.Normalize( new SysVec3( looks.y, looks.z, looks.x ) ), halfView);
		if ( Application.IsHeadless ) return;
		var at = new SysVec3( ear.y, ear.z, ear.x ) / Metre;
		if ( (look -= delta) <= 0 ) { look = 0.5f; Look( members, at, crowds ); }   // twice a second (UpdatesPerSecond)
		foreach ( var r in rides ) Travel( r, at );
		Speak( at, delta );
		Blow( at, roof.Enclosed );
		Hear();
		foreach ( var v in voices ) Place( v, at, delta, roof.Decibels );
		if ( job is { IsCompleted: false } ) return;

		// what was made goes out, what is over goes, and the next moments are made
		foreach ( var v in voices )
		{
			if ( v.Count > 0 ) { v.Streams ??= v.Made.Select( _ => FrostbiteStreams.Rent( SoundGraphVoice.Rate, 1 ) ).ToArray(); for ( int c = 0; c < v.Streams.Length; c++ ) v.Streams[c].WriteData( v.Made[c].AsSpan( 0, v.Count ) ); v.Written += v.Count; v.Count = 0; }
			foreach ( var said in v.Sound.Sent ) v.Says?.Invoke( said, v.At ); v.Sound.Sent.Clear();
		}
		voices.AddRange( added ); added.Clear();
		for ( int i = voices.Count - 1; i >= 0; i-- ) if ( Ended( voices[i] ) ) { Stop( voices[i] ); voices.RemoveAt( i ); }
		List<(Voice Voice, int Count)> due = null;
		foreach ( var v in voices )
		{
			if ( !v.Placed || v.Sound.Over ) continue;   // one that is over only plays out what it has
			int room = SoundGraphVoice.Rate / 4; if ( v.Streams is not null ) room = Math.Min( room - v.Queued, v.Room );
			room = Math.Min( room, SoundGraphVoice.Rate / 4 ) / SoundGraphVoice.Step * SoundGraphVoice.Step; if ( room <= 0 ) continue;
			v.Sound.Cut = v.Patch.Outdoor ? roof.Cut : 24000; v.Sound.MixGain = v.Patch.Outdoor ? roof.Decibels : 0; if ( v.Amount is not null ) v.Sound.Given[Amount] = v.Amount(); v.Give?.Invoke( v.Sound ); if ( v.Going ) v.Sound.End();
			(due ??= new()).Add( (v, room) );
		}
		if ( due is not null ) job = Background.Run( () => { foreach ( var (v, count) in due ) { v.Made ??= Enumerable.Range( 0, v.Patch.Around ).Select( _ => new short[SoundGraphVoice.Rate / 4] ).ToArray(); v.Count = v.Sound.Read( v.Made, count ); } } );
	}

	static readonly uint Amount = SoundGraph.Id( "Amount" );
	readonly List<Voice> added = new();   // while the list is gone through

	Voice Begin( object key, SoundGraph patch, Func<SysVec3, SysVec3?> where, Func<float> speed = null ) { var v = new Voice { Key = key, Patch = patch, Where = where, Speed = speed, Sound = new( patch, shelf, random ) { Keep = true, Window = Mix?.Window }, Heard = patch.Scope is null ? 1 : 0, Born = ++births }; added.Add( v ); return v; }
	long births;

	/// <summary>
	/// Of each scope's voices, those its stages keep are heard (the game's "Closest 1": one propaganda speaker, one blimp, one boat at a time;
	/// two traffic lanes, two crowds). The others go on unheard and come back when they are among the kept again.
	/// </summary>
	void Hear()
	{
		foreach ( var v in voices ) v.Silenced = false;
		foreach ( var group in voices.Where( v => v.Patch.Scope is not null && v.Placed && !v.Going ).GroupBy( v => v.Patch.Scope ) )
		{
			IEnumerable<Voice> kept = group;
			foreach ( var (kind, count, byDistance, nearest, keepOldest) in group.Key.Stages )
			{
				if ( count <= 0 ) continue;
				if ( kind == "Sort" && byDistance ) kept = (nearest ? kept.OrderBy( v => v.Far ) : kept.OrderByDescending( v => v.Far )).Take( count );
				else if ( kind == "Max" ) kept = (keepOldest ? kept.OrderBy( v => v.Born ) : kept.OrderByDescending( v => v.Born )).Take( count );
			}
			var heard = kept.ToHashSet(); foreach ( var v in group ) v.Silenced = !heard.Contains( v );
		}
	}

	// ---- who is heard

	void Look( IEnumerable<(string Crowd, CrowdSimulation.Member Member)> members, SysVec3 at, bool crowds )
	{
		var all = crowds ? members.Where( m => m.Member.Present ).ToLookup( m => m.Crowd[(m.Crowd.LastIndexOf( '/' ) + 1)..], m => m.Member, StringComparer.OrdinalIgnoreCase ) : null;
		foreach ( var f in followers )
		{
			var here = all?[f.Tracker.Swarm].ToList() ?? new();
			var near = here.OrderBy( m => SysVec3.Distance( m.Position, at ) - (f.Members.Any( p => p?.Key == m ) ? StickyMember : 0) ).Take( f.Members.Length ).Cast<object>().ToList();
			Fill( f.Members, near, ( key, i ) => { var m = (CrowdSimulation.Member)key; return Begin( m, f.Tracker.Members[i], _ => m.Present ? m.Position : null, () => m.Speed ); }, ( key, i ) => f.Tracker.Members[i].Reach( SysVec3.Distance( ((CrowdSimulation.Member)key).Position, at ) ) );

			if ( f.Lines.Length == 0 ) continue;
			var ways = crowds && (here.Count > 0 || f.Tracker.Swarm.StartsWith( "car", StringComparison.OrdinalIgnoreCase )) ? f.Ways.Select( w => (Way: w, Far: SysVec3.Distance( On( w, at ), at )) ).Where( w => w.Far < 400 ).OrderBy( w => w.Far - (f.Lines.Any( l => l?.Key is (SysVec3, SysVec3) and var held && held.Equals( w.Way ) ) ? StickyLine : 0) ).Take( f.Lines.Length ).Select( w => (object)w.Way ).ToList() : new();
			Fill( f.Lines, ways, ( key, i ) =>
			{
				var way = ((SysVec3, SysVec3))key; var up = new SysVec3( 0, f.Tracker.Lines[i].Up, 0 ); float amount = 0; float next = 0;
				var v = Begin( key, f.Tracker.Lines[i].Sound, ear => On( way, ear ) + up, () => 0 );
				// how busy it is there: all of it from two people on, which is where the patch has it full if ten are a crowd. That ten is ours
				v.Amount = () => { if ( RealTime.Now < next ) return amount; next = RealTime.Now + 0.5f; return amount = Math.Clamp( present[f.Tracker.Swarm].Count( m => SysVec3.Distance( m.Position, v.At - up ) < 20 ) / 10f, 0, 1 ); };
				return v;
			}, ( key, i ) => f.Tracker.Lines[i].Sound.Reach( SysVec3.Distance( On( ((SysVec3, SysVec3))key, at ), at ) ) );
		}
		present = all ?? nobody;
	}
	static readonly ILookup<string, CrowdSimulation.Member> nobody = Array.Empty<CrowdSimulation.Member>().ToLookup( _ => "" );
	ILookup<string, CrowdSimulation.Member> present = nobody;

	static SysVec3 On( (SysVec3 A, SysVec3 B) way, SysVec3 p ) { var d = way.B - way.A; return way.A + d * Math.Clamp( SysVec3.Dot( p - way.A, d ) / MathF.Max( d.LengthSquared(), 0.01f ), 0, 1 ); }

	/// <summary>Who lost their place goes, whoever is new takes one that is free.</summary>
	static void Fill( Voice[] places, List<object> near, Func<object, int, Voice> begin, Func<object, int, float> loud )
	{
		for ( int i = 0; i < places.Length; i++ ) if ( places[i] is { } v && (v.Going || !near.Contains( v.Key )) ) { v.Going = true; places[i] = null; }
		foreach ( var key in near )
		{
			if ( places.Any( p => p is not null && p.Key.Equals( key ) ) ) continue;
			int free = Array.IndexOf( places, null ); if ( free < 0 ) break; if ( loud( key, free ) >= Quietest ) places[free] = begin( key, free );
		}
	}

	/// <summary>A timeline's sound begins and ends at its moments, whichever way the timeline runs.</summary>
	void Travel( Ride r, SysVec3 at )
	{
		var timeline = r.Sound.Carrier.Motion.Timeline; float t = timeline.At( Time.Now ), was = r.Was; r.Was = t;
		float from = timeline.Rate < 0 ? -1 : 1, into = ((t - r.Sound.Start.Value) * from % timeline.Length + timeline.Length) % timeline.Length, lasts = r.Sound.Stop is { } stop ? ((stop - r.Sound.Start.Value) * from % timeline.Length + timeline.Length) % timeline.Length : timeline.Length;
		bool on = into < lasts;
		if ( !on ) { if ( r.Voice is not null ) { r.Voice.Going = true; r.Voice = null; } return; }
		if ( r.Voice is not null && !r.Voice.Going ) return;
		var place = r.Sound.Carrier.World( Time.Now ).Translation; if ( r.Sound.Sound.Reach( SysVec3.Distance( place, at ) ) < Quietest ) { r.Voice = null; return; }
		r.Voice = Begin( r, r.Sound.Sound, _ => r.Sound.Carrier.World( Time.Now ).Translation ); r.Voice.Before = 3;
		// it says when it has gone by: the rails ring there
		r.Voice.Says = ( said, where ) => { if ( said == r.Sound.Passing && r.Sound.Behind is { } behind ) Begin( new object(), behind, _ => where, () => 0 ); };
	}

	/// <summary>
	/// The speakers: the gates follow the player, the channels tick on the level's clock (their delays count world time), and each open
	/// gate says one of its things. One too far to be heard is left out (ours, to save the work: it would be silent).
	/// </summary>
	void Speak( SysVec3 at, float delta )
	{
		if ( speakers.Count == 0 ) return;
		double now = Time.Now; List<string> ticked = null;
		foreach ( var (channel, period) in periods )
		{
			float c = clocks.GetValueOrDefault( channel ) + delta; if ( period > 0 && c >= period ) { c -= period; (ticked ??= new()).Add( channel ); }
			clocks[channel] = c;
		}
		foreach ( var k in speakers )
		{
			// a trigger that is switched off has everybody leave it (TriggerOnLeaveOnDisable)
			var a = k.Says; float far = SysVec3.Distance( a.Position( now ), at ); bool inside = a.Running( Clock ) && SysVec3.Distance( a.GateAt( now ), at ) < a.Radius;
			if ( inside != k.Inside ) { k.Open = inside; k.Inside = inside; }
			// the blimp's engine, from coming within its sphere until leaving it
			if ( a.Hum is { } hum )
			{
				if ( inside && k.Hum is null && hum.Reach( far ) >= Quietest ) { k.Hum = Begin( k, hum, _ => a.Position( Time.Now ) ); Roomy( k.Hum ); k.Hum.Sound.Watch = a.Pulse; }
				else if ( !inside && k.Hum is not null ) { k.Hum.Going = true; k.Hum = null; }
				else if ( k.Hum is { Going: true } ) k.Hum = null;
			}
			if ( ticked is null || !k.Open || a.Channel is null || a.Says.Length == 0 || !ticked.Contains( a.Channel ) ) continue;
			var says = a.Says[random.Next( a.Says.Length )]; if ( says.Reach( far ) < Quietest ) continue;
			Roomy( Begin( a, says, _ => a.Position( Time.Now ) ) );
		}
	}

	/// <summary>
	/// Made at half the level and played twice as loud: up close, the club (two outputs, a kick at full scale) is more than sixteen bits hold.
	/// </summary>
	static void Roomy( Voice v ) { v.Sound.Level = 0.5f; v.Level = 2; }

	/// <summary>
	/// The wind up high (altitude_wind): nothing up to 50 metres over the streets, all of it from 500, less of it indoors; gusts now and then.
	/// Its four channels stand around you and do not turn with you. The streets are taken to be at height 0.
	/// </summary>
	void Blow( SysVec3 at, float enclosed )
	{
		float high = Math.Clamp( (at.Y - 50) / 450, 0, 1 ); if ( windPatch is null || high <= 0.002f || wind is { Going: false } ) { (windHigh, windInside) = (high, enclosed); return; }
		(windHigh, windInside) = (high, enclosed); wind = Begin( "wind", windPatch, ear => windHigh > 0.001f ? ear : null, () => 0 );
		wind.Give = v => { v.Given[High] = windHigh; v.Given[Inside] = windInside; };
	}
	SoundGraph windPatch; Voice wind; float windHigh, windInside; static readonly uint High = 2069856039, Inside = SoundGraph.Id( "Indooriness" );   // outputs of soundarea_mixer; the first one's name is not known

	// ---- how it is heard

	SysVec3 facing; float halfView = 45;

	// for telling what is worth playing, 1 is 60 dB (ours); how loud it is played is the game's mix
	static float Loudness( Voice v ) => v.Far < 0 ? 0 : v.Patch.Reach( v.Far );

	void Place( Voice v, SysVec3 ear, float delta, float decibels )
	{
		if ( v.Where( ear ) is { } at )
		{
			float far = SysVec3.Distance( at, ear ), step = v.Placed ? SysVec3.Distance( at, v.At ) : 0;
			if ( !Busy )
			{
				// what is suddenly elsewhere - the camera, a train back at its start - has not flown there
				float closing = v.Far < 0 || delta <= 0 ? 0 : (v.Far - far) / delta, pace = v.Speed?.Invoke() ?? (delta > 0 ? step / delta : 0); if ( MathF.Abs( closing ) > 250 ) closing = 0; if ( pace > 250 ) pace = 0;
				float ease = v.Far < 0 ? 1 : Math.Clamp( delta * 8, 0, 1 );
				v.Sound.Closing += (closing - v.Sound.Closing) * ease; v.Sound.Velocity += (pace - v.Sound.Velocity) * ease; v.Sound.Distance = far;
				if ( far > 0.01f && facing != SysVec3.Zero ) { var to = (at - ear) / far; v.Sound.Off = MathF.Acos( Math.Clamp( SysVec3.Dot( to, facing ), -1, 1 ) ) * 180 / MathF.PI; v.Sound.Elevation = MathF.Asin( Math.Clamp( to.Y, -1, 1 ) ) * 180 / MathF.PI; v.Sound.HalfView = halfView; }
			}
			(v.At, v.Far, v.Placed) = (at, far, true);
		}
		else v.Going = true;
		v.Share = Math.Clamp( v.Share + (v.Going ? -delta : delta) * 2.5f, 0, 1 ); v.Idle = Loudness( v ) < Quietest ? v.Idle + delta : 0;
		v.Heard = Math.Clamp( v.Heard + (v.Silenced ? -delta : delta) * 8, 0, 1 );
		if ( v.Streams is null ) return;
		// the game's mix: its power told, suspended under the window's bottom (the outdoor groups' decibels went in as its mix group's gain)
		Mix?.Add( v.Sound.Power * v.Share * v.Share * v.Heard * v.Heard ); bool suspended = Mix is not null && Mix.Suspended( ref v.Below, v.Sound.Loudest, delta );
		var place = MeshSetModelLoader.ToSbox( v.At ) * Metre; var from = MeshSetModelLoader.ToSbox( ear ) * Metre; if ( v.Before > 0 && v.Far > v.Before * 2 ) place += (from - place).Normal * v.Before * Metre;
		v.Handles ??= new SoundHandle[v.Streams.Length];
		for ( int c = 0; c < v.Streams.Length; c++ )
		{
			if ( v.Handles[c] is null )
			{
				v.Handles[c] = v.Streams[c].Play( 0 ); if ( v.Handles[c] is not { } fresh ) { v.Going = true; return; }
				// distance, pitch and echo are the patch's own; walls in between are the engine's (HFDampingObstruction)
				fresh.DistanceAttenuation = false; fresh.ReverbEnabled = false; fresh.AirAbsorption = false; fresh.DopplerScale = 0; fresh.OcclusionEnabled = v.Streams.Length == 1;
			}
			// all around, as the ambience's beds are, or where it is
			if ( v.Streams.Length == 4 ) { v.Handles[c].Position = from + Rotation.FromYaw( CatalystAmbience.Corners[c] ).Forward * 100; v.Handles[c].SpacialBlend = 1; } else { v.Handles[c].Position = place; v.Handles[c].SpacialBlend = Math.Clamp( v.Far / 2, 0, 1 ); }
			v.Handles[c].Volume = suspended ? 0 : v.Share * v.Heard * v.Level * Frostbite3.Base.SoundLevels.Master;
		}
	}
	bool Busy => job is { IsCompleted: false };

	static bool Ended( Voice v ) => v.Going && v.Share <= 0 || v.Idle > 2 && (v.Going = true) || v.Sound.Over && (v.Streams is null || v.Queued == 0) || v.Handles is { } all && all.Any( h => h is not null && (!h.IsValid() || h.IsStopped) );

	void Stop( Voice v )
	{
		v.Going = true; if ( v.Streams is null ) { if ( v.Handles is not null ) foreach ( var h in v.Handles ) h?.Stop( 0.05f ); return; }
		for ( int c = 0; c < v.Streams.Length; c++ ) FrostbiteStreams.Return( v.Streams[c], v.Handles is { } hs && c < hs.Length ? hs[c] : null );
		v.Streams = null; v.Handles = null;
	}

	public void Quiet() { foreach ( var v in voices.Concat( added ) ) Stop( v ); voices.Clear(); added.Clear(); foreach ( var f in followers ) { Array.Clear( f.Members ); Array.Clear( f.Lines ); } foreach ( var r in rides ) r.Voice = null; foreach ( var k in speakers ) k.Hum = null; }

	public void Dispose() { Quiet(); rides.Clear(); speakers.Clear(); playingFor.Clear(); }
}
