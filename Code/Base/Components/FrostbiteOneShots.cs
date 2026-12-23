using System;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// Sounds that happen once: a swing, a blow, a shout. The game's patches are worked out from beginning to end on another thread, for
/// the distance they are heard from, and then played where they belong (see <see cref="SoundGraph"/>). How loud is the game's mix
/// (<see cref="FrostbiteMix"/>): what of a patch has EnableHdr is made as loud as its gain and fade say and put in the HDR window as it is
/// played, step by step; the rest is made apart, and played as it was made.
/// </summary>
[Alias( "Catalyst.CatalystOneShots", "Frostbite3.MirrorsEdgeCatalyst.CatalystOneShots" )]
public sealed class FrostbiteOneShots : GameObjectSystem<FrostbiteOneShots>
{
	const float Metre = MeshSetModelLoader.MetresToUnits; const int Rate = SoundGraphVoice.Rate, StepSize = SoundGraphVoice.Step;

	/// <summary>One stream of a shot: what of it is in the HDR window, or what is not.</summary>
	internal sealed class Lane
	{
		public short[] Data; public SoundStream Stream; public SoundHandle Handle; public int Sent;
		/// <summary>What undoes its being made smaller: the voice's <see cref="SoundGraphVoice.Level"/> and the room sixteen bits have.</summary>
		public float Scale = 1;
		public int Played => Stream is null ? 0 : Math.Clamp( Sent - Stream.QueuedSampleCount, 0, Data.Length );
	}

	/// <summary>What a shot's thread makes: its two lanes (either may be null), its patch's Loudness, and its steps for the window.</summary>
	internal sealed record Made( short[] Hdr, float HdrScale, short[] Plain, float PlainScale, int Rate, System.Collections.Generic.List<SoundGraphVoice.HdrStep> Steps );

	public sealed class Shot
	{
		internal Task<Made> Making; internal Func<Vector3?> Where; internal Action Then; internal float Wait, Left, Below, Factor = -1; internal bool Spoken, Over, Begun; internal Vector3 At;
		internal Lane Hdr, Plain; internal System.Collections.Generic.List<SoundGraphVoice.HdrStep> Steps;
		/// <summary>What this one takes the place of once it is its turn.</summary>
		internal Shot Before;
		/// <summary>What a voice is heard through: how it fades.</summary>
		internal SoundGraph.Part Through;
		public void Stop() { Over = true; Then = null; }
		/// <summary>Its loudest over the last moments heard (0..1 of full scale): what a VuMeter (Peak) after it reads (Faith's breathing pauses on it).</summary>
		public float Peak( float seconds )
		{
			if ( Over || (Hdr ?? Plain) is not { Data: { } data, Stream: not null } lane ) return 0; int end = lane.Played, start = Math.Max( 0, end - (int)(seconds * Rate) ); int most = 0;
			for ( int i = start; i < end; i++ ) most = Math.Max( most, Math.Abs( (int)data[i] ) ); return most / 32768f;
		}
	}

	readonly List<Shot> shots = new(); static readonly object shelf = new(); static SoundShelf waves; static FrostbiteFileSystem from; static readonly Dictionary<string, SoundGraph> graphs = new(); static readonly Random random = new();
	public FrostbiteOneShots( Scene scene ) : base( scene ) => Listen( Stage.FinishUpdate, 10, Update, "CatalystOneShots" );

	static SoundShelf Shelf( FrostbiteFileSystem fs ) { if ( from != fs ) { (from, waves) = (fs, new( fs, f => Task.FromResult( f() ) )); graphs.Clear(); } return waves; }
	internal static void Clear() { lock ( shelf ) { from = null; waves = null; graphs.Clear(); } }

	float Far( Vector3 at ) => Vector3.DistanceBetween( at, Sound.Listener.Position ) / Metre;

	/// <summary>Whether somewhere is under a roof, for the few that sound otherwise there. The game has areas for it; a look upwards is ours.</summary>
	float Roofed( Vector3 at ) => Scene.Trace.Ray( at, at + Vector3.Up * 25 * Metre ).WithoutTags( "trigger", "npc", "player", "debris", "ragdoll", FrostbiteLevel.Invisible ).Run().Hit ? 1 : 0;

	/// <summary>Made at half its level, to leave room where several layers play together; made up for when it is played.</summary>
	const float Room = 0.5f;

	/// <summary>One of a patch's sounds. Some are for what comes to a stop: they listen for its speed to drop. Others go on until something else happens, so many seconds later.</summary>
	internal Shot Play( GameMount host, string patch, uint what, Func<Vector3?> where, float after = 0, float speed = 0, (uint, float)[] given = null, bool stops = false, (float After, uint What)? until = null, float within = 80, (uint Name, string Wave)? asset = null )
	{
		if ( Application.IsHeadless || host?.Frostbite is not { } fs || where() is not { } at ) return null; float far = Far( at ); if ( far > within ) return null; float roofed = within > 80 ? Roofed( at ) : 0;
		Scene.GetSystem<FrostbiteMix>()?.For( host );
		return Add( Background.Run( () =>
		{
			lock ( shelf )
			{
				// a recording handed in through an asset parameter (a security camera's line through its speaker): a graph of its own
				var cupboard = Shelf( fs ); string key = asset is { } handed ? $"{patch}|{handed.Wave}" : patch;
				if ( !graphs.TryGetValue( key, out var g ) ) { graphs[key] = g = SoundGraph.Read( fs, patch ); if ( g is not null && asset is { } a ) g.Assets[a.Name] = a.Wave; } if ( g is null ) return null;
				var v = new SoundGraphVoice( g, cupboard, random, what ) { Distance = far, Velocity = speed, Level = Room, Steps = new() }; v.Given[SoundGraph.Area] = roofed; foreach ( var (name, value) in given ?? [] ) v.Given[name] = value;
				// what has EnableHdr and what has not, apart when the patch has both
				bool both = g.AnyHdr && g.AnyPlain;
				var rows = new short[g.Around][]; for ( int i = 0; i < rows.Length; i++ ) rows[i] = new short[Rate / 10];
				short[][] apart = null; if ( both ) { apart = new short[g.Around][]; for ( int i = 0; i < apart.Length; i++ ) apart[i] = new short[Rate / 10]; }
				var all = new List<int>( Rate ); var plain = both ? new List<int>( Rate ) : null; int most = 1, mostPlain = 1;
				float ends = until?.After ?? -1;
				while ( !v.Over && all.Count < Rate * 6 )
				{
					if ( ends >= 0 && all.Count >= ends * Rate ) { ends = -1; v.Tell( until.Value.What ); }
					int got = v.Read( rows, Rate / 10, apart ); if ( stops ) v.Velocity = 0; if ( got <= 0 ) break;
					for ( int i = 0; i < got; i++ )
					{
						int sum = 0; foreach ( var r in rows ) sum += r[i]; all.Add( sum ); most = Math.Max( most, Math.Abs( sum ) );
						if ( plain is null ) continue; sum = 0; foreach ( var r in apart ) sum += r[i]; plain.Add( sum ); mostPlain = Math.Max( mostPlain, Math.Abs( sum ) );
					}
				}
				// several recordings at once can be more than there is room for: the whole is made smaller then, not cut off at the top
				static (short[], float) Fit( List<int> made, int peak ) { float fits = MathF.Min( 1, 32767f / peak ); var data = new short[made.Count]; for ( int i = 0; i < data.Length; i++ ) data[i] = (short)(made[i] * fits); return (data, 1 / (Room * fits)); }
				var (data, scale) = Fit( all, most ); if ( data.Length == 0 ) return null;
				if ( both ) { var (p, ps) = Fit( plain, mostPlain ); return new Made( data, scale, p, ps, Rate, v.Steps ); }
				return g.AnyHdr ? new Made( data, scale, null, 1, Rate, v.Steps ) : new Made( null, 1, data, scale, Rate, v.Steps );
			}
		} ), where, after );
	}

	/// <summary>One take of a recording, as somebody says it: what they said before they leave off.</summary>
	internal Shot Say( GameMount host, string wave, Func<Vector3?> where, Action then = null, float after = 0, SoundGraph.Part through = null )
	{
		if ( Application.IsHeadless || host?.Frostbite is not { } fs || where() is not { } at || Far( at ) > (through is null ? 60 : 100) ) return null;
		Scene.GetSystem<FrostbiteMix>()?.For( host );
		var shot = Add( Background.Run( () => { lock ( shelf ) { var cupboard = Shelf( fs ); int take = cupboard.Choose( wave, random ); if ( take < 0 || cupboard.Piece( wave, take ).Result is not { Channels: 1 } s ) return null; return new Made( s.Data, 1, null, 1, s.Rate, null ); } } ), where, after );
		shot.Spoken = true; shot.Then = then; shot.Through = through; return shot;
	}

	/// <summary>Decibels of somebody speaking, taken as their Loudness: the patches they are said through do not give theirs to the mount. Ours.</summary>
	const float Speaks = 76;

	Shot Add( Task<Made> making, Func<Vector3?> where, float after ) { var s = new Shot { Making = making, Where = where, Wait = after }; shots.Add( s ); return s; }

	void Update()
	{
		for ( int i = shots.Count - 1; i >= 0; i-- )
		{
			var s = shots[i]; if ( Step( s ) ) continue;
			shots.RemoveAt( i ); foreach ( var lane in new[] { s.Hdr, s.Plain } ) if ( lane is not null ) FrostbiteStreams.Return( lane.Stream, lane.Handle ); if ( !s.Over ) s.Then?.Invoke(); s.Over = true;
		}
	}

	static bool Feed( Lane lane )
	{
		if ( lane is null ) return true;
		if ( lane.Sent < lane.Data.Length ) { int room = Math.Min( lane.Data.Length - lane.Sent, lane.Stream.MaxWriteSampleCount ); if ( room > 0 ) { lane.Stream.WriteData( lane.Data.AsSpan( lane.Sent, room ) ); lane.Sent += room; } }
		if ( lane.Handle is null ) { if ( lane.Stream.Play( 0 ) is not { } h ) return false; lane.Handle = h; h.DistanceAttenuation = false; h.AirAbsorption = false; h.DopplerScale = 0; h.OcclusionEnabled = true; }
		return lane.Handle.IsValid();
	}

	/// <summary>False once it is over.</summary>
	bool Step( Shot s )
	{
		if ( s.Over || s.Making.IsFaulted ) return false; if ( (s.Wait -= Time.Delta) > 0 || !s.Making.IsCompleted ) return true;
		if ( !s.Begun )
		{
			s.Begun = true; s.Before?.Stop(); s.Before = null; if ( s.Making.Result is not { } made ) return false;
			Lane Lane( short[] data, float scale ) => data is { Length: > 0 } ? new Lane { Data = data, Scale = scale, Stream = FrostbiteStreams.Rent( made.Rate, 1 ) } : null;
			(s.Hdr, s.Plain, s.Steps) = (Lane( made.Hdr, made.HdrScale ), Lane( made.Plain, made.PlainScale ), made.Steps); if ( s.Hdr is null && s.Plain is null ) return false;
			s.Left = (float)Math.Max( made.Hdr?.Length ?? 0, made.Plain?.Length ?? 0 ) / made.Rate + 0.15f;
		}
		if ( s.Where() is { } at ) s.At = at;
		if ( !Feed( s.Hdr ) || !Feed( s.Plain ) ) return false;
		float far = Far( s.At );
		foreach ( var lane in new[] { s.Hdr, s.Plain } ) if ( lane?.Handle is { } h ) { h.Position = s.At; h.SpacialBlend = Math.Clamp( far / 2, 0, 1 ); }

		var mix = Scene.GetSystem<FrostbiteMix>(); var w = mix.Window; float hdr, loudest;
		if ( s.Spoken )
		{
			// a line: through a patch's output, faded as that fades; without one it halves with twice the distance from two metres on (ours)
			var t = s.Through; float fade = t is not null ? t.Fade( far ) : 20 * MathF.Log10( MathF.Min( 2 / MathF.Max( far, 0.1f ), 1 ) ), gain = t?.Gain ?? 0;
			if ( t is { Hdr: false } ) (hdr, loudest) = (MathF.Pow( 10, (gain + fade) / 20 ), w.Top + fade);
			else
			{
				float level = MathF.Max( 0, Speaks + gain ) + fade, vu = s.Peak( 0.05f ); hdr = w.Gain( MathF.Max( 0, level ) ); loudest = level;
				if ( vu > 0 ) mix.Add( MathF.Pow( 10, (level + 20 * MathF.Log10( vu )) / 10 ) );
			}
		}
		else if ( s.Steps is { Count: > 0 } steps )
		{
			// the step now heard: its loudest output with EnableHdr in the window, its power told to the mix
			var st = steps[Math.Clamp( (s.Hdr ?? s.Plain).Played / StepSize, 0, steps.Count - 1 )]; mix.Add( st.Power );
			if ( st.Level > -1000 ) s.Factor = w.Gain( st.Level, st.Bypass ) / MathF.Pow( 10, st.Baked / 20 );
			hdr = MathF.Max( s.Factor, 0 ); loudest = MathF.Max( st.Level, st.Plain > -1000 ? w.Top + st.Plain : -1000 );
		}
		else (hdr, loudest) = (1, w.Top);
		bool suspended = mix.Suspended( ref s.Below, loudest, Time.Delta );
		if ( s.Hdr?.Handle is { } a ) a.Volume = suspended ? 0 : s.Hdr.Scale * hdr * SoundLevels.Master;
		if ( s.Plain?.Handle is { } b ) b.Volume = suspended ? 0 : s.Plain.Scale * SoundLevels.Master;
		return (s.Left -= Time.Delta) > 0;
	}
}
