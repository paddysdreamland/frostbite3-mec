using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The city's ambience, as its sound layers have it (<see cref="Ambience"/>): beds of four channels around the listener that stay
/// fixed to the world when you turn, the sounds that stand somewhere, and the far-off ones now and then.
///
/// Areas are taken in the order of their priority, as the game's area manager does (read 2026-12-22): those of one priority share what
/// the ones above left, each held to it but never below its own MinRelevanceBudget. Priority 0 takes nothing from anybody: those are
/// water, scaffolding and the like, lying on top of whatever else there is.
/// </summary>
public sealed class CatalystAmbience : IDisposable
{
	/// <summary>
	/// The user's trim on the ambience, on top of the game's mix (FrostbiteMix, 2026-12-22): 1 is as the game has it, 0 is off. How loud
	/// a bed is, against all else heard, is the game's: its Loudness placed in the HDR window. (Before, this was the level of a bed marked
	/// 65 dB, ours, and the user's ear had settled on 0.1: about what the game's window gives.)
	/// </summary>
	[ConVar( "mec_ambience_volume", Saved = true, Help = "Trim on Catalyst's ambience over the game's own mix: 1 is the game's, 0 is off" )]
	public static float Volume { get => SoundLevels.Ambience; set => SoundLevels.Ambience = value; }

	// left front, right front, left back, right back: two pairs that belong together, by how alike the recordings' channels are
	internal static readonly float[] Corners = [45, -45, 135, -135];
	const float Metre = MeshSetModelLoader.MetresToUnits, SpeakerDistance = 100, Quietest = 0.002f;
	const int MostSpots = 12;

	/// <summary>One recording being heard.</summary>
	sealed class Voice
	{
		public AmbientSound Sound; public SoundFeed Feed; public SoundStream[] Streams; public SoundHandle[] Handles; public short[][] Rows; public short[] Both;
		public SysVec3? Place;         // where it stands; none: around the listener
		/// <summary>Wanted and Gain: how much of the recording goes into its patch (the areas' shares, its Amplitude); the game's mix makes the output as loud as it is.</summary>
		public float Wanted, Gain, Idle, Peak, Below; public bool Once, Dry;
	}

	readonly CatalystMount mount; readonly Scene scene; readonly Ambience city; readonly DistrictMap map;
	readonly Dictionary<string, Ambience> prefabs = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<object, Voice> voices = new(); readonly Dictionary<AmbienceArea, float> levels = new(); readonly Dictionary<DistantSound, float> due = new(); readonly Dictionary<string, SoundPieces> waves = new( StringComparer.OrdinalIgnoreCase );
	readonly List<(AmbienceArea Area, float Share, float Amplitude, SysVec3 Nearest)> heard = new(); readonly Random random = new();
	readonly RoomSense room = new(); HashSet<Surface> ducts;
	float think; int district = -1;

	public CatalystAmbience( CatalystMount mount, Scene scene, Ambience city, DistrictMap map ) => (this.mount, this.scene, this.city, this.map) = (mount, scene, city, map);

	public void Add( string bundle, Ambience found ) { if ( found is not null && found.Areas.Count + found.Spots.Count > 0 ) prefabs[bundle] = found; }
	public void Unload( string bundle ) => prefabs.Remove( bundle );

	/// <summary>What the roof over the listener takes from everything outdoors, and above which frequency nothing is left.</summary>
	public float OutdoorDecibels => room.OutdoorDecibels;
	public float OutdoorCut => room.OutdoorCut;
	public float Enclosed => room.Enclosed;

	public string Status => $"district {district}, enclosed {room.Enclosed:0.00}, walls {room.Distance:0.0} m: " + (heard.Count == 0 ? "nothing" : string.Join( ", ", heard.Where( h => h.Amplitude > 0.01f && h.Area.Sound is not null ).Select( h => $"{h.Area.Sound.Name} {h.Amplitude:0.00} at {h.Area.Sound.Loudness:0} dB" ) )) + $"; {voices.Count} voices";

	Vector3 Listener()
	{
		foreach ( var l in scene.GetAllComponents<AudioListener>() ) return l.WorldPosition;
		return scene.Camera is { } camera ? camera.WorldPosition : Vector3.Zero;
	}

	static SysVec3 Game( Vector3 v ) => new( v.y / Metre, v.z / Metre, v.x / Metre );
	static Vector3 Units( SysVec3 v ) => MeshSetModelLoader.ToSbox( v ) * Metre;
	static float Power( float decibels ) => MathF.Pow( 10, decibels / 20 );

	/// <param name="seconds">the city's time of day</param>
	public void Update( float seconds, float delta )
	{
		if ( Application.IsHeadless ) return;
		var ear = Listener(); var at = Game( ear );
		bool silent = Volume <= 0;
		if ( (think -= delta) <= 0 || silent ) { Think( at, seconds, 0.1f - MathF.Min( think, 0 ), silent ); think = 0.1f; }
		List<object> gone = null;
		foreach ( var (key, v) in voices ) if ( !Play( v, ear, at, delta ) ) (gone ??= new()).Add( key );
		if ( gone is not null ) foreach ( var key in gone ) { Stop( voices[key] ); voices.Remove( key ); }
	}

	/// <summary>What should be heard here and how loud.</summary>
	void Think( SysVec3 at, float seconds, float passed, bool silent )
	{
		foreach ( var v in voices.Values ) if ( !v.Once ) v.Wanted = 0;
		heard.Clear(); if ( silent ) { foreach ( var v in voices.Values ) v.Wanted = 0; return; }
		district = map?.At( at ) ?? 0;

		var areas = prefabs.Values.SelectMany( p => p.Areas ).Concat( city.Areas ).ToList();
		Feel( at, areas, passed );

		// how much of each area is here, by place, hour, district and room
		foreach ( var area in areas )
		{
			float rule = area.Rule.At( seconds, district, room );
			if ( area.Rule.Glide > 0 ) { float was = levels.TryGetValue( area, out var l ) ? l : rule, step = passed / area.Rule.Glide; levels[area] = rule = was + Math.Clamp( rule - was, -step, step ); }
			if ( rule <= 0 || area.Sound is null && area.Distant is null || area.Presence( at, out var nearest ) is var here && here <= 0 ) continue;
			heard.Add( (area, rule * here, 0, nearest) );
		}
		// shared out the game's way (its area manager, 1432bf110): highest priority first from a budget of 1; every area of one priority draws
		// on the same remainder, its share held to that remainder but not below its own MinRelevanceBudget; the next priority gets what
		// the group above left after what it took; priority 0 is outside the budget
		float left = 1; heard.Sort( ( a, b ) => b.Area.Priority.CompareTo( a.Area.Priority ) );
		for ( int i = 0; i < heard.Count; )
		{
			int end = i; while ( end < heard.Count && heard[end].Area.Priority == heard[i].Area.Priority ) end++;
			bool free = heard[i].Area.Priority == 0; float took = 0;
			for ( ; i < end; i++ )
			{
				float share = free ? heard[i].Share : MathF.Min( heard[i].Share, MathF.Max( left, heard[i].Area.Floor ) ); took += share;
				heard[i] = heard[i] with { Amplitude = heard[i].Area.Amplitude( MathF.Min( share, 1 ) ) };
			}
			if ( !free ) left = MathF.Max( 0, left - took );
		}

		foreach ( var (area, share, amplitude, nearest) in heard )
		{
			if ( amplitude < Quietest ) continue;
			if ( area.Distant is not null && amplitude > 0.5f ) foreach ( var far in area.Distant ) Afar( far, at, passed, amplitude );
			if ( area.Sound is null ) continue;
			float loud = amplitude * area.Sound.Amplitude;
			// one voice for a bed however many areas ask for it: the city's own and Anchor's are the same recording
			if ( Want( area.Sound.Flat ? area.Sound.Wave : area, area.Sound, area.Sound.Flat ? null : nearest ) is { } v ) v.Wanted = MathF.Sqrt( v.Wanted * v.Wanted + loud * loud );
		}

		// the loudest of those that stand somewhere, of those in the HDR window
		var near = prefabs.Values.SelectMany( p => p.Spots ).Concat( city.Spots ).Select( s => (Spot: s, Out: Output( s.Sound, SysVec3.Distance( s.Position, at ) )) ).Where( s => s.Out.Heard && s.Spot.Sound.Amplitude * s.Out.Gain > 0.0005f ).OrderByDescending( s => s.Spot.Sound.Amplitude * s.Out.Gain ).Take( MostSpots );
		foreach ( var (spot, _) in near ) if ( Want( spot, spot.Sound, spot.Position ) is { } v ) v.Wanted = spot.Sound.Amplitude;
	}

	/// <summary>Look at the room around the listener, with the game's rays but for <see cref="RoomSense.Rays"/>.</summary>
	void Feel( SysVec3 at, List<AmbienceArea> areas, float passed )
	{
		ducts ??= mount.PhysicsMaterials.All.Where( m => m.Value.Sound == RoomSense.Duct ).Select( m => mount.GetSurface( m.Key ) ).Where( s => s is not null ).ToHashSet();
		var from = Units( at );
		(float, bool) Ray( Rotation way, float metres )
		{
			var hit = scene.Trace.Ray( from, from + way.Forward * metres * Metre ).WithoutTags( "player", "trigger" ).IgnoreDynamic().Run();
			return (hit.Hit ? hit.Distance / Metre : -1, hit.Hit && hit.Surface is not null && ducts.Contains( hit.Surface ));
		}
		Span<(float, bool)> hits = stackalloc (float, bool)[RoomSense.Rays.Length];
		for ( int i = 0; i < hits.Length; i++ ) { var (side, up, _) = RoomSense.Rays[i]; hits[i] = Ray( Rotation.From( -up, -side, 0 ), RoomSense.Length ); }

		// an area set by hand knows better than rays: the one of the highest priority here
		float kind = 0; int highest = 0;
		foreach ( var area in areas ) if ( area.Kind != 0 && area.Shapes.Count > 0 && area.Priority >= highest && area.Presence( at, out _ ) is var here && here > 0 ) { kind = area.Priority > highest ? area.Kind * here : MathF.Max( kind, area.Kind * here ); highest = area.Priority; }
		room.Update( hits, Ray( Rotation.From( 90, 0, 0 ), RoomSense.Length ).Item2, kind, passed );
	}

	/// <summary>A far-off sound, when it is due: somewhere around the listener, between its nearest and its farthest.</summary>
	void Afar( DistantSound far, SysVec3 at, float passed, float amplitude )
	{
		float Wait() => far.MinDelay + random.NextSingle() * MathF.Max( 0, far.MaxDelay - far.MinDelay );
		if ( !due.TryGetValue( far, out var wait ) ) wait = Wait() * random.NextSingle();
		if ( (wait -= passed) > 0 ) { due[far] = wait; return; }
		due[far] = Wait();
		float angle = random.NextSingle() * MathF.Tau, distance = far.MinDistance + random.NextSingle() * (far.MaxDistance - far.MinDistance);
		var place = at + new SysVec3( MathF.Cos( angle ), 0, MathF.Sin( angle ) ) * distance;
		if ( Want( new object(), far.Sound, place ) is { } v ) { v.Once = true; v.Wanted = v.Gain = amplitude * far.Sound.Amplitude; }
	}

	/// <summary>
	/// How loud its output is, by the game's mix: with EnableHdr its Loudness, gain, mix group (the outdoor groups a roof turns down) and fade
	/// placed in the HDR window; without, only its gain, mix group and fade. Heard: not under the window's bottom. Level: what is held against it.
	/// </summary>
	(float Gain, float Level, float Own, float Fade, bool Heard) Output( AmbientSound s, float metres )
	{
		var w = scene.GetSystem<FrostbiteMix>()?.Window ?? new HdrWindow(); float fade = s.Curve.Length > 0 ? s.Fade( metres ) : 0, group = s.Outdoor ? room.OutdoorDecibels : 0;
		float own = MathF.Max( 0, s.Loudness + s.Gain + group );
		if ( s.Hdr ) { float level = MathF.Max( 0, own + fade ); return (w.Gain( level, s.Bypass ), level, own, fade, w.Within( level )); }
		return (MathF.Pow( 10, (s.Gain + group + fade) / 20 ), w.Top + fade, own, fade, w.Within( w.Top + fade ));
	}

	Voice Want( object key, AmbientSound sound, SysVec3? place )
	{
		if ( voices.TryGetValue( key, out var v ) ) { if ( !v.Once ) v.Place = place; return v; }
		if ( !waves.TryGetValue( sound.Wave, out var pieces ) ) waves[sound.Wave] = pieces = Sounds.Open( mount.Frostbite, sound.Wave );
		if ( pieces is null ) return null;
		return voices[key] = new() { Sound = sound, Place = place, Feed = new( pieces, sound, random, Background.Run ) };
	}

	/// <summary>Keep one voice fed, placed and at its loudness. False once it is over.</summary>
	bool Play( Voice v, Vector3 ear, SysVec3 at, float delta )
	{
		// a third of a second from nothing to full: areas fade by where you are, this only takes the steps out
		v.Gain += Math.Clamp( v.Wanted - v.Gain, -3 * delta, 3 * delta ); v.Idle = v.Wanted < Quietest && v.Gain < Quietest ? v.Idle + delta : 0;
		if ( v.Idle > 2 ) return false;
		if ( !v.Feed.Ready ) return true;
		if ( v.Streams is null )
		{
			if ( v.Feed.Channels is < 1 or > 4 ) return false;
			// what stands somewhere comes from one point. Four channels stand around you; two are just left and right (the air ducts)
			bool stereo = v.Place is null && v.Feed.Channels == 2; int count = v.Place is null && !stereo ? v.Feed.Channels : 1; if ( stereo ) v.Both = new short[v.Feed.Rate / 8 * 2];
			v.Rows = Enumerable.Range( 0, v.Feed.Channels ).Select( _ => new short[v.Feed.Rate / 8] ).ToArray(); v.Streams = new SoundStream[count]; v.Handles = new SoundHandle[count];
			for ( int i = 0; i < count; i++ ) v.Streams[i] = FrostbiteStreams.Rent( v.Feed.Rate, stereo ? 2 : 1 );
		}

		if ( v.Sound.Outdoor ) v.Feed.LowPass = room.OutdoorCut;
		// half a second ahead, the same for every channel
		for ( int guard = 0; guard < 8 && !v.Dry; guard++ )
		{
			int room = v.Feed.Rate / 2 - v.Streams[0].QueuedSampleCount; foreach ( var s in v.Streams ) room = Math.Min( room, s.MaxWriteSampleCount );
			int count = Math.Min( room, v.Rows[0].Length ); if ( count < 256 ) break;
			int got = v.Feed.Read( v.Rows, 0, count );
			if ( got > 0 )
			{
				// what goes in, for its VuMeter: the loudest of what was just written
				int most = 0; foreach ( var row in v.Rows ) for ( int i = 0; i < got; i++ ) most = Math.Max( most, Math.Abs( (int)row[i] ) ); v.Peak = most / 32768f;
				if ( v.Both is { } both ) { for ( int i = 0; i < got; i++ ) (both[2 * i], both[2 * i + 1]) = (v.Rows[0][i], v.Rows[1][i]); v.Streams[0].WriteData( both.AsSpan( 0, got * 2 ) ); }
				else if ( v.Streams.Length == 1 && v.Rows.Length > 1 ) for ( int i = 0; i < got; i++ ) { int sum = 0; foreach ( var row in v.Rows ) sum += row[i]; v.Rows[0][i] = (short)(sum / v.Rows.Length); }
				if ( v.Both is null ) for ( int c = 0; c < v.Streams.Length; c++ ) v.Streams[c].WriteData( v.Rows[c].AsSpan( 0, got ) );
			}
			if ( v.Feed.Ended ) v.Dry = true;
			if ( got < count ) break;
		}

		// the game's mix: the output placed in the HDR window, its power told, suspended under the window's bottom
		var mix = scene.GetSystem<FrostbiteMix>(); var output = Output( v.Sound, v.Place is { } stands ? SysVec3.Distance( stands, at ) : 0 ); float going = MathF.Min( v.Gain, 4 );
		if ( v.Sound.Hdr && going * v.Peak > 0 ) mix?.Add( MathF.Pow( 10, (output.Own + output.Fade + 20 * MathF.Log10( going * v.Peak )) / 10 ) );
		bool suspended = mix is not null && mix.Suspended( ref v.Below, output.Level, delta );
		for ( int c = 0; c < v.Streams.Length; c++ )
		{
			if ( v.Handles[c] is null )
			{
				v.Handles[c] = v.Streams[c].Play( 0 ); if ( v.Handles[c] is not { } fresh ) return false;
				// recorded as it is heard: nothing of the engine's own distance or rooms; its walls only for what stands behind them
				fresh.DistanceAttenuation = false; fresh.ReverbEnabled = false; fresh.AirAbsorption = false; fresh.DopplerScale = 0; fresh.OcclusionEnabled = v.Place is not null && v.Sound.Muffled;
			}
			var handle = v.Handles[c]; if ( !handle.IsValid() || handle.IsStopped ) return false;
			if ( v.Place is { } place )
			{
				float far = SysVec3.Distance( place, at ); handle.Position = Units( place ); handle.SpacialBlend = Math.Clamp( far / 2, 0, 1 );   // inside it, it has no direction
			}
			else if ( v.Streams.Length == 1 ) { handle.Position = ear; handle.SpacialBlend = 0; }
			else { handle.Position = ear + Rotation.FromYaw( Corners[c] ).Forward * SpeakerDistance; handle.SpacialBlend = 1; }
			handle.Volume = suspended ? 0 : going * output.Gain * Volume * SoundLevels.Master;
		}
		return !(v.Dry && v.Streams.All( s => s.QueuedSampleCount == 0 ));   // what was written has gone out: it plays out as it is (FrostbiteStreams)
	}


	void Stop( Voice v )
	{
		if ( v.Streams is null ) { if ( v.Handles is not null ) foreach ( var h in v.Handles ) h?.Stop( 0.05f ); return; }
		// one that ran dry plays out what it holds as it is; one that is stopped fades
		bool ended = v.Dry && v.Streams.All( s => s.QueuedSampleCount == 0 );
		for ( int c = 0; c < v.Streams.Length; c++ ) FrostbiteStreams.Return( v.Streams[c], v.Handles is { } hs && c < hs.Length ? hs[c] : null, finish: ended );
		v.Streams = null; v.Handles = null;
	}


	/// <summary>Stop everything that plays; the next <see cref="Update"/> starts again.</summary>
	public void Quiet() { foreach ( var v in voices.Values ) Stop( v ); voices.Clear(); heard.Clear(); }

	public void Dispose()
	{
		Quiet(); prefabs.Clear(); levels.Clear(); due.Clear(); waves.Clear();
	}

	/// <summary>What is playing, and what the level has that is not played yet.</summary>
	[ConCmd( "mec_ambience" )]
	public static void Report()
	{
		if ( Sandbox.Game.ActiveScene?.GetAllComponents<CatalystLevel>().FirstOrDefault()?.Sounds is not { } a ) { Log.Info( "Catalyst: no ambience here" ); return; }
		Log.Info( $"Catalyst ambience, {a.Status}" );
		foreach ( var h in a.heard ) Log.Info( $"  {h.Area.Priority,3} {h.Area.Sound?.Name ?? "only far off"}, marked {h.Area.Sound?.Loudness} dB: share {h.Share:0.00}, amplitude {h.Amplitude:0.00} ({h.Area.Layer})" );
		foreach ( var v in a.voices.Values.Where( v => v.Place is not null ) ) Log.Info( $"  at {SysVec3.Distance( v.Place.Value, Game( a.Listener() ) ):0} m {v.Sound.Name}: {v.Gain:0.000}" );
		foreach ( var s in a.city.Skipped.Distinct() ) Log.Info( "  not played: " + s );
	}
}
