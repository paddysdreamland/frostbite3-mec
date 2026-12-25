using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Frostbite3.Formats;

/// <summary>One <see cref="SoundGraph"/> playing: ten milliseconds at a time, mono.</summary>
public sealed class SoundGraphVoice
{
	public const int Rate = 48000, Step = 480; const float Seconds = (float)Step / Rate;

	sealed class Player { public Task<SoundSamples> Wave; public double At; public float Wait, Pitch, Gain; public bool Waiting, On, Fresh; public SoundFeed Feed; public short[][] Rows; public string Source; public int Take = -1, Segment; public bool Releasing, Going; public float[] Last, Cut; }
	sealed class Memory { public float Value, Time, Level, From; public bool Was, On, Set, Releasing, Decaying; public float[] Z; public float[] Echo; public int Head; public double Phase; }

	readonly SoundGraph graph; readonly SoundShelf shelf; readonly Random random; readonly float[] values; readonly bool[] fired; readonly string[] waves;
	readonly Dictionary<SoundGraph.Part, Memory> memory = new(); readonly Dictionary<SoundGraph.Part, Player> players = new(); readonly List<SoundGraph.Part> finished = new();
	readonly float[][][] buffers; HashSet<uint> coming = new() { SoundGraph.Start }, now = new(); float time, distance = -1; readonly float[] o1, o2; readonly float[][] mix; bool ending, begun;

	/// <summary>Metres, metres a second, and how fast it comes nearer.</summary>
	public float Distance = 100, Velocity, Closing;
	/// <summary>
	/// Degrees between where the listener looks and where it is, half the view's width, and degrees above the listener's level. Patches
	/// ask for these (OrientationNode, PhysicsNode.ElevationAngle): the blimp is louder looked at. How the game measures them is not in the
	/// data; ours: the share of half the view it is inside it (1 straight ahead, 0 at the edge, below 0 outside), and up is above.
	/// </summary>
	public float Off, HalfView = 45, Elevation;
	/// <summary>Nothing above this many hertz: what a roof overhead leaves.</summary>
	public float Cut = 24000;
	/// <summary>How much of it is written down. Several layers of a shot are more than sixteen bits hold.</summary>
	public float Level = 1;
	/// <summary>
	/// Every take its samplers can play is decoded when it begins and kept while it plays (<see cref="SoundShelf.Keep"/>): for a voice that goes
	/// on (the club, a speaker, a traffic lane), whose takes would otherwise be decoded only when picked, and start late. A one-shot made
	/// whole at once needs it not. Asked for on its first step, on the thread that makes it.
	/// </summary>
	public bool Keep; bool kept;
	/// <summary>Values given to the patch from outside, by the hash of their name.</summary>
	public readonly Dictionary<uint, float> Given = new();
	/// <summary>Events the patch has sent outside since they were last taken.</summary>
	public readonly List<uint> Sent = new();
	/// <summary>Values the patch gives out, by the hash of their name: the club's beat, which the lights there take.</summary>
	public readonly Dictionary<uint, float> Gives = new();
	/// <summary>One given-out value kept for every step made (the last 2.5 s), so that what is heard now can be told apart from what is already made ahead.</summary>
	public uint Watch; readonly float[] watched = new float[256]; long made;
	/// <summary>The watched value at a step counted from the first; outside what is kept, the nearest kept.</summary>
	public float WatchedAt( long step ) { long last = made - 1; if ( last < 0 ) return 0; step = Math.Clamp( step, Math.Max( 0, made - watched.Length ), last ); return watched[step % watched.Length]; }
	/// <summary>What a voice sends into another voice's later plugin: a compressor's sidechain, by voice and place.</summary>
	readonly Dictionary<(int, int), float[]> sides = new();
	/// <summary>Nothing is playing or about to any more: no recording, no tone and no sequencer going (a timer that has not gone off yet does not count, as before).</summary>
	/// <summary>
	/// A patch that lives on between its sounds (Faith's sound entities: their patches are persistent, IsPersistent in the data): with
	/// <see cref="Keep"/>, its recordings stay decoded until it is ended, not only while something sounds (SoundShelf.Spare). Her voices had
	/// neither until 2026-12-23: every take was decoded when picked, on the shared background queue, and the shelf's 40 places churned under
	/// her five layers of random takes, so steps started late and the next step found the sampler still busy and was dropped (user: "some of
	/// Faith's sounds get skipped"; a 75 s capture: 20 of 83 drops on concrete, whose 0.11-0.24 s steps cannot overlap at 0.20-0.30 s apart).
	/// The game keeps a patch's sound data loaded while it lives.
	/// </summary>
	public bool Lasting;
	/// <summary>Told to stop (End): its recordings may go once it is quiet.</summary>
	public bool Ended => ending;
	public bool Over => begun && coming.Count == 0 && after.Count == 0 && players.Values.All( p => !p.On && !p.Waiting ) && !memory.Any( m => m.Key.Kind is "SinePlayer" or "EventSequencer" && m.Value.On );

	/// <summary>
	/// Where one output stands, for a patch whose outputs stand in different places (a film's two speakers, each at a screen): how far off, how
	/// many degrees from where the listener looks, and how much is in between (<see cref="SoundGraph.Part.Cutoff"/>). <see cref="There"/>: it is
	/// suddenly somewhere else, not on its way.
	/// </summary>
	public sealed class Spot { public SoundGraph.Part Output; public float Metres = 100, Off, Walls; public bool There = true; internal float At; internal float[] Z = new float[8]; }
	/// <summary>The outputs by name, a row of <see cref="Read"/> for each, when they are kept apart; null: they all stand at <see cref="Distance"/> and are one.</summary>
	public readonly Spot[] Spots;
	/// <summary>The next step's samples of the recording the patch is given from outside, when whoever plays it has it in hand (a long film, read as it goes).</summary>
	public float[] Fed;

	/// <param name="first">the event it begins with, if not Start: a patch can hold the sounds of many things</param>
	/// <param name="apart">its outputs stand in different places: <see cref="Spots"/></param>
	public SoundGraphVoice( SoundGraph graph, SoundShelf shelf, Random random, uint? first = null, bool apart = false )
	{
		if ( apart ) Spots = graph.Outputs.OrderBy( o => o.Called, StringComparer.Ordinal ).Select( o => new Spot { Output = o } ).ToArray(); int around = apart ? Spots.Length : graph.Around;
		if ( first is { } begins ) coming = new() { begins };
		(this.graph, this.shelf, this.random) = (graph, shelf, random); values = new float[graph.Values]; fired = new bool[graph.Values]; waves = new string[graph.Values];
		(o1, o2) = (new float[around], new float[around]); mix = Enumerable.Range( 0, around ).Select( _ => new float[Step] ).ToArray();
		buffers = graph.Voices.Select( v => Enumerable.Range( 0, v.Channels ).Select( _ => new float[Step] ).ToArray() ).ToArray();
		foreach ( var n in graph.Nodes.Concat( graph.Nodes.SelectMany( n => n.Parts ) ) ) { memory[n] = new(); if ( n.Kind is "Sampler" or "DivisibleLoopPlayer" ) players[n] = new(); }
		foreach ( var n in graph.Nodes ) if ( n.Kind == "NumberGenerator" ) Put( n, "Y", n.A + random.NextSingle() * (n.B - n.A) );
		foreach ( var e in graph.Nodes.Where( n => n.Kind == "Send" ).SelectMany( n => n.Parts ) ) if ( !e.Event ) Gives[e.Hash] = 0;
		foreach ( var (_, jobs) in graph.Voices ) foreach ( var j in jobs ) if ( j.Work == SoundGraph.Work.Send && j.Slot > 0 ) sides[(j.To, j.Slot)] = new float[Step];
	}

	/// <summary>Let it end the way the patch ends.</summary>
	public void End() { if ( ending ) return; ending = true; coming.Add( SoundGraph.Stop ); }
	/// <summary>It is wanted again before it had ended: it goes on living.</summary>
	public void Again() => ending = false;
	/// <summary>Something happens to it.</summary>
	public void Tell( uint what )
	{
		// what comes after a stop comes a step later: a trigger and a release in one step end silent (0x142fee450)
		if ( what != SoundGraph.Stop && coming.Contains( SoundGraph.Stop ) ) after.Add( what ); else coming.Add( what );
		Listener?.Invoke( graph.Name, -1, "event", what.ToString() );
	}
	readonly List<uint> after = new();

	/// <summary>
	/// For the debug tools: every event told, every sampler started and every trigger not taken because the sampler still sounds
	/// (patch, node, what, detail). Null unless a capture listens; called from the thread that makes the sound.
	/// </summary>
	public static Action<string, int, string, string> Listener;

	float Of( SoundGraph.Part n, string port, float none = 0 ) => n.Ports.TryGetValue( port, out var p ) ? p.From >= 0 ? values[p.From] : p.Number : none;
	static bool Connected( SoundGraph.Part n, string port ) => n.Ports.TryGetValue( port, out var p ) && p.From >= 0;
	bool Fired( SoundGraph.Part n, string port ) => n.Ports.TryGetValue( port, out var p ) && p.From >= 0 && fired[p.From];
	void Put( SoundGraph.Part n, string port, float v ) { if ( n.Ports.TryGetValue( port, out var p ) && p.From >= 0 ) values[p.From] = float.IsFinite( v ) ? v : 0; }
	void Fire( SoundGraph.Part n, string port ) { if ( n.Ports.TryGetValue( port, out var p ) && p.From >= 0 ) fired[p.From] = true; }

	/// <summary>The place of the output an entry measures.</summary>
	Spot Where( SoundGraph.Part entry ) { if ( Spots is not null && entry.Of >= 0 ) foreach ( var s in Spots ) if ( s.Output.Index == entry.Of ) return s; return null; }

	/// <summary>
	/// How loud each of its <see cref="Spots"/> would be, without making a sound: the gains before the output in the output's own voice, the output's
	/// own and its fade. For telling what is worth playing.
	/// </summary>
	public void Weigh( Span<float> to )
	{
		Think(); Loudness( to );
	}

	/// <summary>How loud each of its <see cref="Spots"/> is as it was last reckoned (<see cref="Weigh"/>, <see cref="Read"/>).</summary>
	public void Loudness( Span<float> to )
	{
		to.Clear(); if ( Spots is null ) return;
		foreach ( var (_, jobs) in graph.Voices )
		{
			float gain = 1; foreach ( var j in jobs ) if ( j.Work == SoundGraph.Work.Filter && j.Part.Kind == "Gain" ) gain *= Of( j.Part, "Amplitude", 1 );
			foreach ( var j in jobs ) if ( j.Work == SoundGraph.Work.Output ) for ( int i = 0; i < Spots.Length && i < to.Length; i++ ) if ( Spots[i].Output == j.Part ) to[i] = gain * MathF.Pow( 10, (j.Part.Gain + MixGain + j.Part.Fade( Spots[i].At )) / 20 );
		}
	}

	// ---- the sums

	void Think()
	{
		Array.Clear( fired ); (now, coming) = (coming, now); coming.Clear(); if ( after.Count > 0 ) { coming.UnionWith( after ); after.Clear(); }
		// between two frames of the game it goes on as it went
		if ( distance < 0 ) distance = Distance; else { distance -= Closing * Seconds; distance += (Distance - distance) * 0.15f; }
		if ( Spots is not null ) foreach ( var s in Spots ) { s.At = s.There ? s.Metres : s.At + (s.Metres - s.At) * 0.15f; s.There = false; }
		foreach ( var n in graph.Nodes )
		{
			var m = memory[n];
			switch ( n.Kind )
			{
				case "Receive": foreach ( var e in n.Parts ) if ( graph.Assets.TryGetValue( e.Hash, out var handed ) ) { if ( e.Ports.TryGetValue( "Out", out var into ) && into.From >= 0 ) waves[into.From] = handed; } else if ( !e.Event ) Put( e, "Out", Given.TryGetValue( e.Hash, out var given ) ? given : e.Amount ); else if ( now.Contains( e.Hash ) ) Fire( e, "Out" ); break;
				case "MixerReceive": foreach ( var e in n.Parts ) Put( e, "Out", Given.GetValueOrDefault( e.Hash ) ); break;
				case "MinMax": { float a = Of( n, "X" ), b = Of( n, "Y" ); Put( n, "Max", MathF.Max( a, b ) ); Put( n, "Min", MathF.Min( a, b ) ); break; }
				case "RangeMapper": { float v = Of( n, "In" ), hit = n.HasDefault ? n.Default : 0; foreach ( var r in n.Ranges ) if ( v >= r.From && (v < r.To || v == r.To && r.From == r.To) ) { hit = r.Value; break; } Put( n, "Out", hit ); break; }
				case "Send": foreach ( var e in n.Parts ) if ( e.Event && Fired( e, "In" ) ) { coming.Add( e.Hash ); Sent.Add( e.Hash ); } else if ( !e.Event ) Gives[e.Hash] = Of( e, "In" ); break;
				case "Physics": Put( n, "Distance", distance ); Put( n, "Velocity", Velocity ); Put( n, "RelativeVelocity", MathF.Abs( Closing ) ); Put( n, "ElevationAngle", Elevation ); foreach ( var e in n.Parts ) Put( e, "Distance", Where( e )?.At ?? distance ); break;
				case "Orientation": foreach ( var e in n.Parts ) Put( e, "ListenerFovRelativeAngle", 1 - (Where( e )?.Off ?? Off) / MathF.Max( HalfView, 1 ) ); break;
				case "ScaleClamp": { float a = Of( n, "InMin" ), b = Of( n, "InMax" ), x = Of( n, "OutMin" ), y = Of( n, "OutMax" ); Put( n, "Out", x + (y - x) * (a == b ? 0 : Math.Clamp( (Of( n, "In" ) - a) / (b - a), 0, 1 )) ); break; }
				case "Lfo": Put( n, "Out", n.A + (n.B - n.A) * Wander( n, m ) ); break;
				case "NumberGenerator": if ( Fired( n, "Trigger" ) ) Put( n, "Y", n.A + random.NextSingle() * (n.B - n.A) ); break;
				case "SimpleTransform": Put( n, "Z", Sum( n.Operation, Of( n, "X" ), Of( n, "Y" ), n.Degrees ) ); break;
				case "MultipleTransform": { float v = Of( n, "X" ); foreach ( var t in n.Parts ) v = Sum( t.Operation, v, Of( t, "Y" ), t.Degrees ); Put( n, "Result", v ); break; }
				case "ParameterFilterLp": m.Value = m.Set ? m.Value + (Of( n, "In" ) - m.Value) * (1 - MathF.Exp( -MathF.Tau * Of( n, "Hz" ) * Seconds )) : Of( n, "In" ); m.Set = true; Put( n, "Out", m.Value ); break;
				case "ParameterFilterLinear": m.Value = m.Set ? m.Value + Math.Clamp( Of( n, "In" ) - m.Value, -Of( n, "ReleaseSpeed" ) * Seconds, Of( n, "AttackSpeed" ) * Seconds ) : Of( n, "In" ); m.Set = true; Put( n, "Out", m.Value ); break;
				case "Delta": foreach ( var d in n.Parts ) { var q = memory[d]; float v = Of( d, "In" ); Put( d, "Delta", q.Set ? v - q.Value : 0 ); (q.Value, q.Set) = (v, true); } break;
				case "Condition": foreach ( var c in n.Parts ) { var q = memory[c]; bool yes = True( c.Operation, Of( c, "X" ), Of( c, "Y" ) ); Put( c, "True", yes ? 1 : 0 ); if ( yes && !q.Was && q.Set ) Fire( c, "True" ); (q.Was, q.Set) = (yes, true); } break;
				case "ConditionValue": foreach ( var c in n.Parts ) Put( c, "Out", True( c.Operation, Of( c, "X" ), Of( c, "Y" ) ) ? c.IfTrue : c.IfFalse ); break;
				case "SinePlayer": if ( Fired( n, "Start" ) ) m.On = true; if ( Fired( n, "Stop" ) ) m.On = false; break;
				case "EventSequencer": Sequence( n, m ); break;
				case "EventGate": m.Time -= Seconds; if ( Fired( n, "In" ) && m.Time <= 0 && (!Connected( n, "Enable" ) || Of( n, "Enable" ) > 0) ) { m.Time = Of( n, "CoolDownTime" ); Fire( n, "Out" ); } break;
				case "LogicalExpression": if ( n.Parts.Any( i => Fired( i, "Trigger" ) ) ) Fire( n, "Trigger" ); break;   // only ever "or"
				case "WaveSwitcher":
				{
					if ( n.Waves.Length == 0 || !n.Ports.TryGetValue( "Wave", out var to ) || to.From < 0 ) break;
					// where its index is not given it may begin anywhere (RandomStartIndex: the stumbles, bullet impacts and melee foley have
					// played their first recording only until 2026-12-18), and told to move on it goes to any of them, or the next
					// an index past the end is DefaultIndex (0 in all but three patches), then counted round (0x142fe8fc0, 0x142fe7810, 0x142fe10c0). Until
					// 2026-12-25 it was the last recording: faith_handplant has 35, so her hands on wood, metal grates and the city's concrete (50 and up)
					// played the garbage bag's
					int waved = n.Waves.Length, otherwise = (int)Of( n, "DefaultIndex" );
					if ( Connected( n, "Index" ) ) m.Value = Of( n, "Index" );
					else
					{
						if ( !m.Set ) (m.Value, m.Set) = (n.RandomStart || n.Shuffled ? random.Next( waved ) : otherwise, true);
						if ( Fired( n, "Advance" ) ) m.Value = n.Shuffled ? random.Next( waved ) : (m.Value + 1) % waved;
					}
					int which = (int)m.Value; if ( which < 0 || which >= waved ) which = otherwise; waves[to.From] = n.Waves[(which % waved + waved) % waved]; break;
				}
				// no entry for the value: the one for DefaultCaseValue, else what it gave last (0x143005a30)
				case "ValueSelector": { float v = Of( n, "Value" ), d = Of( n, "DefaultCaseValue" ); if ( (n.Parts.FirstOrDefault( i => i.Amount == v ) ?? n.Parts.FirstOrDefault( i => i.Amount == d )) is { } hit ) m.Value = Of( hit, "Input" ); Put( n, "Out", m.Value ); break; }
				// a value past the end sets nothing off, unless WrapValue counts it round (0x143044c20)
				case "DeMux": if ( Fired( n, "Trigger" ) && n.Parts.Count > 0 ) { int at = (int)Of( n, "Value" ); if ( n.Wraps ) at = (at % n.Parts.Count + n.Parts.Count) % n.Parts.Count; if ( at >= 0 && at < n.Parts.Count ) Fire( n.Parts[at], "Trigger" ); } break;
				case "AreaType": Put( n, "AreaType", Given.GetValueOrDefault( SoundGraph.Area ) ); break;
				// the listener's kind of area, as AreaType (faith_footplant: its output is not connected)
				case "ListenerAreaType": Put( n, "AreaType", Given.GetValueOrDefault( SoundGraph.Area ) ); break;
				// keeps its Value when Save fires; DefaultValue before (faith_footplant: SetInitialValueAsDefault off)
				case "ValueCache": if ( !m.Set ) (m.Value, m.Set) = (Of( n, "DefaultValue" ), true); if ( Fired( n, "Save" ) ) m.Value = Of( n, "Value" ); Put( n, "Out", m.Value ); break;
				case "SequenceGenerator":
				{
					// counts from Min to Max by Step and begins again; Reset takes it back. Ours: it stands at Min until the first trigger moves it on
					// its Min, Max and Step are ports (until 2026-12-18 read as plain numbers, so it stood at 0 and the club restarted its build-up every bar)
					float low = Of( n, "Min", n.A ), high = Of( n, "Max", n.B );
					if ( !m.Set || Fired( n, "Reset" ) ) (m.Value, m.Set) = (low, true);
					// UpdateValueOnEvents off: what listens on the same event still sees the count before it (ours, from the music: so the club's crash and
					// build-up fall on the first bar of a phrase, not the last)
					float shown = m.Value;
					if ( Fired( n, "Trigger" ) ) { m.Value += MathF.Max( Of( n, "Step", 1 ), 0.0001f ); if ( m.Value > high + 0.0001f ) m.Value = low; if ( n.Updates ) shown = m.Value; }
					Put( n, "Value", shown ); break;
				}
				case "Switcher": if ( Fired( n, "Trigger" ) ) foreach ( var e in n.Parts ) if ( e.Amount == Of( n, "Value" ) ) Fire( e, "CaseTrigger" ); break;
				case "Crossfader2": { float c = Math.Clamp( Of( n, "Ctrl" ), 0, 1 ) * MathF.PI / 2; Put( n, "CtrlOut1", MathF.Cos( c ) ); Put( n, "CtrlOut2", MathF.Sin( c ) ); break; }
				case "EventSwitcher": foreach ( var e in n.Parts ) if ( Fired( e, "CaseTrigger" ) ) (m.Value, m.Set) = (e.Amount, true); Put( n, "Value", m.Set ? m.Value : 0 ); break;
				case "SimpleValueSelector": if ( n.Numbers.Length > 0 ) Put( n, "Out", n.Numbers[Math.Clamp( (int)Of( n, "Index" ), 0, n.Numbers.Length - 1 )] ); break;
				case "Timer":
				{
					float period = MathF.Max( Of( n, "Period", 1 ), 0.001f ); if ( Fired( n, "Start" ) ) (m.On, m.Time) = (true, 0); if ( Fired( n, "Stop" ) ) m.On = false;
					if ( m.On && (m.Time += Seconds) >= period ) { Fire( n, "Tick" ); if ( n.Repeating ) m.Time -= period; else { m.On = false; m.Time = period; } }
					Put( n, "Progress", Math.Clamp( m.Time / period, 0, 1 ) ); break;
				}
				case "Adsr": Envelope( n, m ); break;
				case "MultiCrossfader": CrossFade( n, m ); break;
				case "Sampler": Trigger( n ); break;
				case "DivisibleLoopPlayer": Pieces( n ); break;
			}
		}
		time += Seconds; begun = true;
	}

	static string Last( string how ) => how[(how.LastIndexOf( '_' ) + 1)..];
	/// <summary>A sine is of X times Y: Y is 6.28 or 360 (with degrees) for one turn, or a frequency.</summary>
	static float Sum( string how, float x, float y, bool degrees = false ) => Last( how ) switch
	{
		"Multiply" => x * y, "Divide" => y == 0 ? 1e9f : x / y, "Add" => x + y, "Subtract" => x - y, "Min" => MathF.Min( x, y ), "Max" => MathF.Max( x, y ),
		"Sine" => MathF.Sin( x * y * (degrees ? MathF.PI / 180 : 1) ), "Cosine" => MathF.Cos( x * y * (degrees ? MathF.PI / 180 : 1) ), "Power" => MathF.Pow( x, y ), "Modulus" => y == 0 ? 0 : x % y, "Absolute" => MathF.Abs( x ), _ => x,
	};

	/// <summary>Sets off its events one after another, one every Interval, from the first again after the last; from Start until Stop. Repeat 0 is taken as for ever (the club's goes on as long as one is there).</summary>
	void Sequence( SoundGraph.Part n, Memory m )
	{
		if ( n.Parts.Count == 0 ) return; if ( Fired( n, "Stop" ) ) m.On = false;
		if ( Fired( n, "Start" ) ) { (m.On, m.Time, m.Head) = (true, 0, 0); Fire( n.Parts[0], "Out" ); return; }
		if ( !m.On ) return; float every = MathF.Max( Of( n, "Interval", 0.125f ), 0.01f ); m.Time += Seconds;
		if ( m.Time >= every ) { m.Time -= every; m.Head = (m.Head + 1) % n.Parts.Count; Fire( n.Parts[m.Head], "Out" ); }
	}
	static bool True( string how, float x, float y ) => Last( how ) switch { "Greater" => x > y, "GreaterOrEqual" => x >= y, "Less" => x < y, "LessOrEqual" => x <= y, "Equal" => x == y, "NotEqual" => x != y, _ => false };

	/// <summary>
	/// An "LFO", 0 to 1: a new random value so many times a second, gliding from one to the next. Its shape is in no data. As a sine it
	/// was heard as one (user report 2026-12-17); but a setting asks for a random value to start with, not a phase, and patches have
	/// several with the same numbers side by side, one per recording, which would be one and the same if they were not random.
	/// </summary>
	float Wander( SoundGraph.Part n, Memory m )
	{
		if ( !m.Set ) (m.Set, m.Value, m.Level, m.Time) = (true, n.RandomStart ? random.NextSingle() : 0.5f, random.NextSingle(), 0);
		m.Time += Of( n, "Hz" ) * Seconds; while ( m.Time >= 1 ) (m.Time, m.Value, m.Level) = (m.Time - 1, m.Level, random.NextSingle());
		float t = m.Time * m.Time * (3 - 2 * m.Time); return m.Value + (m.Level - m.Value) * t;
	}

	/// <summary>
	/// Swells and dies away. Where something can release it, it holds until then (S is 1 in every one); where nothing can, it dies away as soon
	/// as it is up: the rails after a monorail, which held on sounded as if its engine had stayed behind (user report 2026-12-17).
	/// </summary>
	void Envelope( SoundGraph.Part n, Memory m )
	{
		float sustain = Math.Clamp( Of( n, "S", 1 ), 0, 1 );
		if ( Fired( n, "Trigger" ) ) { (m.On, m.Releasing, m.Decaying, m.Level) = (true, false, false, 0); Fire( n, "TriggerOutput" ); }
		if ( Fired( n, "Release" ) && m.On && !m.Releasing ) (m.Releasing, m.From) = (true, m.Level);
		// straight lines, ours: up to 1 over A, down to S over D, and from where it is to nothing over R
		if ( m.On && m.Releasing ) { m.Level -= MathF.Max( m.From, 0.01f ) * Seconds / MathF.Max( Of( n, "R" ), 0.001f ); if ( m.Level <= 0 ) { (m.On, m.Level) = (false, 0); Fire( n, "Finished" ); } }
		else if ( m.On && m.Decaying ) m.Level = MathF.Max( sustain, m.Level - (1 - sustain) * Seconds / MathF.Max( Of( n, "D" ), 0.001f ) );
		else if ( m.On ) { m.Level = MathF.Min( 1, m.Level + Seconds / MathF.Max( Of( n, "A" ), 0.001f ) ); if ( m.Level >= 1 ) m.Decaying = true; }
		if ( m.On && !m.Releasing && m.Decaying && m.Level <= sustain + 0.0001f && !Connected( n, "Release" ) ) (m.Releasing, m.From) = (true, m.Level);
		Put( n, "Value", m.Level * Of( n, "Scale", 1 ) );
	}

	/// <summary>
	/// Groups in the order of the control's value. Each fades out from its FadeBegin to its FadeEnd, and the next one in over the same
	/// stretch; the last ones' are far out of reach (1,000 to 2,000), so they stay. FaderType_Cosine is taken as one that begins and ends
	/// gently: with one that keeps two layers as loud as one, the wind up high was far too loud on the rooftops (user report 2026-12-17).
	/// </summary>
	void CrossFade( SoundGraph.Part n, Memory m )
	{
		if ( Fired( n, "Start" ) ) m.On = true; if ( Fired( n, "Stop" ) ) m.On = false;
		float control = Of( n, "Control" ); var groups = n.Parts.OrderBy( x => Of( x, "FadeBegin" ) ).ToList();
		float Gone( SoundGraph.Part x ) { float a = Of( x, "FadeBegin" ), b = Of( x, "FadeEnd" ); return b <= a ? (control >= a ? 1 : 0) : Math.Clamp( (control - a) / (b - a), 0, 1 ); }
		for ( int i = 0; i < groups.Count; i++ )
		{
			var x = groups[i]; var q = memory[x]; float level = m.On ? (i > 0 ? Cosine( Gone( groups[i - 1] ) ) : 1) * (1 - Cosine( Gone( x ) )) : 0;
			Put( x, "Amplitude", level * Of( x, "FadeAmplitude", 1 ) ); bool on = level > 0.0001f;
			if ( on && !q.Was ) Fire( x, "Start" ); if ( !on && q.Was ) Fire( x, "Stop" ); q.Was = on;
		}
	}

	/// <summary>How long a play that is cut off takes to die away (samples; ours, against the click).</summary>
	const int CutLength = 96;
	static float Cosine( float x ) => 0.5f - 0.5f * MathF.Cos( x * MathF.PI );

	void Trigger( SoundGraph.Part n )
	{
		var p = players[n];
		// a trigger while it still sounds ends that play and begins a new one: the sampler node keeps the trigger pending, sends its SndPlayer
		// command 0 (0x142fef0e6; the player lets go of all its segments at once, 0x142e1a450) and starts when it is silent (0x142fee450, traced
		// 2026-12-25). From 2026-12-22 to then the mount left such a trigger out, which is what the player itself does with a play request it has
		// no free segment for (0x142e19bd0): crouched, every second step was lost, and on metal gantries half of all steps.
		// (The run bass sweetener was once all twelve of its segments in a row, 1.47 s; it is one 0.09-0.15 s hit: SoundPieces.loops.)
		// One that is about to play (its Delay, its recording not decoded yet) goes on as it is (ours: not traced)
		if ( Listener is { } watch && Fired( n, "Trigger" ) )
			watch( graph.Name, n.Index, p.Waiting ? "drop" : p.On ? "again" : "start", $"{System.IO.Path.GetFileName( n.Wave ?? "" )} amp {Of( n, "Amplitude", 1 ):0.00} {(p.On && p.Wave is { IsCompletedSuccessfully: true, Result: { Data.Length: > 0 } now } ? $"{p.At / (now.Data.Length / now.Channels):0.00} through" : p.Waiting ? "waiting" : "")}" );
		if ( Fired( n, "Trigger" ) && !p.Waiting )
		{
			if ( p.On ) p.Cut = p.Last;   // what it was at dies away over the next moment instead of a click (ours)
			string wave = n.Wave; if ( n.Ports.TryGetValue( "ExternalWave", out var given ) && given.From >= 0 ) wave = waves[given.From] ?? wave;
			// which take: the one the patch names by Variation (counted from 1), else as the wave says (SoundShelf.Choose)
			// and which of its segments: SoundPieces.Start (one take can be several segments, played one at a time)
			if ( wave is not null && shelf.Choose( wave, random, (int)MathF.Round( Of( n, "Variation" ) ) ) is >= 0 and var take && shelf.Open( wave ) is { } took )
			{
				int first = took.Start( take, random );
				(p.Wave, p.Wait, p.Waiting, p.On, p.Source, p.Take, p.Segment, p.Releasing, p.Going) = (shelf.Segment( wave, take, first ), Of( n, "Delay" ), true, false, wave, take, first, false, false);
			}
		}
		// a release: with a LeadOut and a looping or instant-release sampler, the play goes over to one of its take's outro segments (0x142fee450 ->
		// 0x142feab10: in the game's patches every looping sampler with a LeadOut also releases instantly, so the segment playing stops); else it stops.
		// Not built: a LeadOut on a sampler that does not loop (2 of the game's samplers, the VTOL weapon servos) and the relative LeadOut (none).
		// Without InstantRelease the segment playing is not stopped (0x142fee450): one that does not loop plays to its end (8 samplers)
		if ( Fired( n, "Release" ) && (n.InstantRelease || n.Looping) )
		{
			int outro = (p.On || p.Waiting) && !p.Releasing && n.LeadOut != 0 && (n.Looping || n.InstantRelease) && p.Take >= 0 && shelf.Open( p.Source ) is { } held ? held.Outro( p.Take, random ) : -1;
			if ( outro < 0 ) (p.On, p.Waiting) = (false, false);
			else (p.Wave, p.Segment, p.Releasing, p.Going, p.Wait, p.Waiting, p.On) = (shelf.Segment( p.Source, p.Take, outro ), outro, true, true, 0, true, false);
		}
		if ( !p.Waiting || (p.Wait -= Seconds) > 0 || !p.Wave.IsCompleted ) return;
		p.Waiting = false;
		if ( p.Wave.IsCompletedSuccessfully && p.Wave.Result is { Data.Length: > 0 } s ) (p.On, p.Fresh, p.At) = (true, !p.Going, n.RandomStart && !p.Going ? random.NextDouble() * s.Data.Length / s.Channels : 0);
	}

	void Pieces( SoundGraph.Part n )
	{
		var p = players[n]; if ( Fired( n, "Stop" ) ) (p.On, p.Feed) = (false, null);
		if ( !Fired( n, "Start" ) || n.Wave is null || shelf.Open( n.Wave ) is not { Count: > 0 } open ) return;
		p.Feed = new( open, new AmbientSound { Wave = n.Wave, Looping = true, Divisible = true, CrossFade = n.CrossFade > 0 ? n.CrossFade : 0.5f }, random, shelf.Run ); (p.On, p.Fresh, p.Rows) = (true, true, null);
	}

	// ---- the sound

	void Play( SoundGraph.Part n, float[][] to )
	{
		var p = players[n]; float gain = Of( n, "Amplitude", 1 ), was = p.Fresh ? gain : p.Gain;
		if ( Fed is { } fed && Connected( n, "ExternalWave" ) ) { foreach ( var row in to ) for ( int i = 0; i < Step; i++ ) row[i] += fed[i] * (was + (gain - was) * i / Step); (p.Gain, p.Fresh) = (gain, false); return; }
		if ( p.Cut is { } cut ) { p.Cut = null; for ( int c = 0; c < to.Length; c++ ) for ( int i = 0; i < CutLength; i++ ) to[c][i] += cut[c % cut.Length] * (1 - (i + 1f) / CutLength); }
		if ( !p.On ) { p.Gain = gain; return; }
		if ( p.Feed is { } feed )
		{
			if ( !feed.Ready || feed.Channels == 0 ) return; p.Rows ??= Enumerable.Range( 0, feed.Channels ).Select( _ => new short[Step] ).ToArray(); int got = feed.Read( p.Rows, 0, Step );
			for ( int c = 0; c < to.Length; c++ ) { var row = p.Rows[c % p.Rows.Length]; for ( int i = 0; i < got; i++ ) to[c][i] += row[i] * (was + (gain - was) * i / Step); }
			(p.Gain, p.Fresh) = (gain, false); return;
		}
		var s = p.Wave.Result; int frames = s.Data.Length / s.Channels;
		// a looping play of a take of one segment goes round it; of several, on through the loop region (SoundPieces.Next); an outro plays once
		bool many = p.Take >= 0 && shelf.Open( p.Source ) is { } segmented && segmented.Segments( p.Take ) > 1, round = n.Looping && !p.Releasing && !many;
		// what comes nearer sounds higher; the patch says how much of that to take, and which of its recordings do
		float bend = n.Bent ? Math.Clamp( 343 / MathF.Max( 343 - graph.Doppler * Closing, 50 ), 0.5f, 2 ) : 1, pitch = Math.Clamp( Of( n, "Pitch", 1 ) * bend, 0.05f, 4 ) * s.Rate / Rate, from = p.Fresh ? pitch : p.Pitch; double at = p.At;
		var last = p.Last is { } held && held.Length == to.Length ? held : p.Last = new float[to.Length];
		for ( int i = 0; i < Step; i++ )
		{
			int a = (int)at;
			if ( a >= frames )
			{
				if ( round ) { at -= frames; a = Math.Min( (int)at, frames - 1 ); }
				else if ( n.Looping && !p.Releasing && many && shelf.Open( p.Source ) is { } going )
				{
					int next = going.Next( p.Take, p.Segment, Of( n, "ShuffleSegments" ) != 0, random ); var t = shelf.Segment( p.Source, p.Take, next ); p.Segment = next;
					if ( t.IsCompletedSuccessfully && t.Result is { Data.Length: > 0 } ns && ns.Channels == s.Channels && ns.Rate == s.Rate ) { at -= frames; p.Wave = t; s = ns; frames = s.Data.Length / s.Channels; a = Math.Min( (int)at, frames - 1 ); }
					else { (p.Wave, p.Waiting, p.Wait, p.On, p.Going) = (t, true, 0, false, true); break; }
				}
				else { p.On = false; if ( p.Last is not null ) Array.Clear( p.Last ); finished.Add( n ); break; }
			}
			int b = a + 1 < frames ? a + 1 : round ? 0 : a; float f = (float)(at - a), g = was + (gain - was) * i / Step;
			for ( int c = 0; c < to.Length; c++ ) { int ch = c % s.Channels; float x = s.Data[a * s.Channels + ch], y = s.Data[b * s.Channels + ch], made = (x + (y - x) * f) * g; to[c][i] += made; if ( i == Step - 1 ) last[c] = made; }
			at += from + (pitch - from) * i / Step;
		}
		(p.At, p.Pitch, p.Gain, p.Fresh) = (at, pitch, gain, false);
	}

	void Filter( SoundGraph.Part n, float[][] x, int voice = 0, int slot = 0 )
	{
		var m = memory[n];
		if ( n.Kind == "SinePlayer" )
		{
			if ( !m.On ) return; double step = Of( n, "Frequency" ) / Rate;
			for ( int i = 0; i < Step; i++ ) { float v = MathF.Sin( (float)(m.Phase * Math.Tau) ) * 32767; foreach ( var row in x ) row[i] += v; m.Phase = (m.Phase + step) % 1; }
			return;
		}
		if ( n.Kind == "DistortionClip" )
		{
			// clipped at ClipLevel, 1 being the loudest a recording can be: our reading
			float top = MathF.Max( Of( n, "ClipLevel", 1 ), 0.001f ) * 32767; foreach ( var row in x ) for ( int i = 0; i < Step; i++ ) row[i] = Math.Clamp( row[i], -top, top );
			return;
		}
		if ( n.Kind == "Compressor" )
		{
			// above Threshold (dBFS) only a Ratio'th of what comes in more comes out; how loud it is, is followed with AttackTime and ReleaseTime, on the
			// sidechain if it has one (the club's kick), on all its channels at once. Textbook, ours
			float threshold = Of( n, "Threshold", -20 ), ratio = MathF.Max( Of( n, "Ratio", 1 ), 1 ), up = 1 - MathF.Exp( -1 / (MathF.Max( Of( n, "AttackTime", 0.01f ), 0.0001f ) * Rate) ), down = 1 - MathF.Exp( -1 / (MathF.Max( Of( n, "ReleaseTime", 0.1f ), 0.0001f ) * Rate) );
			float[] side = Of( n, "UseSidechain" ) > 0 && sides.TryGetValue( (voice, slot), out var s ) ? s : null;
			for ( int i = 0; i < Step; i++ )
			{
				float level = 0; if ( side is not null ) level = MathF.Abs( side[i] ); else foreach ( var row in x ) level = MathF.Max( level, MathF.Abs( row[i] ) );
				m.Value += (level - m.Value) * (level > m.Value ? up : down); float db = 20 * MathF.Log10( MathF.Max( m.Value / 32767, 1e-6f ) ), over = db - threshold;
				if ( over <= 0 ) continue; float g = MathF.Pow( 10, -over * (1 - 1 / ratio) / 20 ); foreach ( var row in x ) row[i] *= g;
			}
			return;
		}
		if ( n.Kind == "LowPassButterworth" ) { Butterworth( n, m, x ); return; }
		if ( n.Kind == "Gain" ) { float g = Of( n, "Amplitude", 1 ), was = m.Set ? m.Value : g; (m.Value, m.Set) = (g, true); foreach ( var row in x ) for ( int i = 0; i < Step; i++ ) row[i] *= was + (g - was) * i / Step; return; }
		if ( n.Kind == "Delay" )
		{
			// what comes out goes back in by the feedback: an echo that dies away, a ringing comb when short
			// read between two samples, and a delay that is swept glides there through the step: the club's hi-hat chorus (1 to 5 ms over 2 s) clicked in whole samples
			// half a second of room to begin with, more when a longer delay is asked for, up to ten: one in the game is 0.625 s (a mission's music),
			// which was cut to 0.5 until 2026-12-19. Grown, what is in it stays where it was in time
			float wants = Math.Clamp( Of( n, "DelayTime" ) * Rate, 1, Rate * 10 ); m.Echo ??= new float[Rate / 2 * x.Length]; int size = m.Echo.Length / x.Length;
			if ( wants > size - 2 )
			{
				int bigger = Math.Max( size * 2, (int)wants + 2 ); var echo = new float[bigger * x.Length];
				for ( int k = 0; k < size; k++ ) Array.Copy( m.Echo, (m.Head + k) % size * x.Length, echo, k * x.Length, x.Length );
				(m.Echo, m.Head, size) = (echo, size, bigger);
			}
			float back = Math.Clamp( wants, 1, size - 2 ), was = m.Set ? m.Value : back; (m.Value, m.Set) = (back, true); float again = Math.Clamp( Of( n, "Feedback" ), 0, 0.95f );
			for ( int i = 0; i < Step; i++ )
			{
				float d = was + (back - was) * i / Step; int whole = (int)d; float part = d - whole; int near = (m.Head - whole + size) % size, past = (near - 1 + size) % size;
				for ( int c = 0; c < x.Length; c++ ) { float v = x[c][i], late = m.Echo[near * x.Length + c] + (m.Echo[past * x.Length + c] - m.Echo[near * x.Length + c]) * part; x[c][i] = late; m.Echo[m.Head * x.Length + c] = v + late * again; }
				m.Head = (m.Head + 1) % size;
			}
			return;
		}
		if ( n.Kind == "Saturation" )
		{
			// a soft clip, ours: the game's tape curve is not in the data. Gain is taken as the drive (0.2 drives it three times over), the
			// peak is kept where it was; Mix blends it with the clean sound. Level and DCBias are not used
			float drive = 1 + 10 * Math.Clamp( Of( n, "Gain" ), 0, 1 ), mix = Math.Clamp( Of( n, "Mix", 1 ), 0, 1 ), keep = 32768 / MathF.Tanh( drive );
			foreach ( var row in x ) for ( int i = 0; i < Step; i++ ) row[i] += (MathF.Tanh( row[i] / 32768 * drive ) * keep - row[i]) * mix;
			return;
		}
		// second order; the plain ones without resonance
		float hertz = Of( n, "Frequency" ), w = MathF.Tau * Math.Clamp( hertz, 1, Rate * 0.45f ) / Rate, cos = MathF.Cos( w ), sin = MathF.Sin( w ), b0, b1, b2, a0, a1 = -2 * cos, a2;
		if ( n.Kind == "PeakingIir2" ) { float q = MathF.Max( Of( n, "Q", 1 ), 0.1f ), amp = MathF.Sqrt( MathF.Max( Of( n, "Amplitude", 1 ), 0.01f ) ), alpha = sin / (2 * q); (b0, b1, b2, a0, a2) = (1 + alpha * amp, -2 * cos, 1 - alpha * amp, 1 + alpha / amp, 1 - alpha / amp); }
		else
		{
			float alpha = sin / MathF.Sqrt( 2 ); (a0, a2) = (1 + alpha, 1 - alpha);
			if ( n.Kind == "HighPassIir2" ) { if ( hertz < 5 ) return; (b0, b1, b2) = ((1 + cos) / 2, -(1 + cos), (1 + cos) / 2); }
			else { if ( hertz < 1 ) { foreach ( var row in x ) Array.Clear( row ); return; } if ( hertz > 20000 ) return; (b0, b1, b2) = ((1 - cos) / 2, 1 - cos, (1 - cos) / 2); }
		}
		(b0, b1, b2, a1, a2) = (b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0); m.Z ??= new float[8];
		for ( int c = 0; c < x.Length; c++ )
		{
			var row = x[c]; float p = m.Z[c * 2], q = m.Z[c * 2 + 1];
			for ( int i = 0; i < Step; i++ ) { float v = row[i], y = b0 * v + p; p = b1 * v - a1 * y + q; q = b2 * v - a2 * y; row[i] = y; }
			(m.Z[c * 2], m.Z[c * 2 + 1]) = (p, q);
		}
	}

	/// <summary>
	/// A low pass of the given order: a second-order stage for each pair of poles, with the Butterworth Q of its place, and a first-order one
	/// when the order is odd. Textbook. Order is a port, unconnected in all 17 of the game's (16 at 4, one at 3); read as a plain field it came
	/// out 2 for every one of them (fixed 2026-12-19).
	/// </summary>
	void Butterworth( SoundGraph.Part n, Memory m, float[][] x )
	{
		// an order that changes starts the stages afresh
		float hertz = Of( n, "Frequency" ); if ( hertz > 20000 ) return;
		int order = Math.Clamp( (int)MathF.Round( Of( n, "Order", n.Order ) ), 1, 8 ), stages = order / 2, single = order % 2, size = (stages * 2 + single) * x.Length;
		if ( m.Z?.Length != size ) m.Z = new float[size];
		float turn = MathF.Tau * Math.Clamp( hertz, 10, Rate * 0.45f ) / Rate, cw = MathF.Cos( turn ), sw = MathF.Sin( turn );
		for ( int k = 0; k < stages; k++ )
		{
			// the pair's angle from the negative real axis: (2k + 1) / 2N of a half turn, (k + 1) / N when N is odd
			float q = 1 / (2 * MathF.Cos( MathF.PI * (2 * k + 1 + single) / (2 * order) )), alpha = sw / (2 * q), a0 = 1 + alpha;
			float b0 = (1 - cw) / 2 / a0, b1 = (1 - cw) / a0, b2 = b0, a1 = -2 * cw / a0, a2 = (1 - alpha) / a0;
			for ( int c = 0; c < x.Length; c++ ) { var row = x[c]; int z = (k * x.Length + c) * 2; float p = m.Z[z], r = m.Z[z + 1]; for ( int i = 0; i < Step; i++ ) { float v = row[i], y = b0 * v + p; p = b1 * v - a1 * y + r; r = b2 * v - a2 * y; row[i] = y; } (m.Z[z], m.Z[z + 1]) = (p, r); }
		}
		if ( single == 0 ) return;
		// the odd pole: a one-pole low pass, bilinear
		float t = MathF.Tan( turn / 2 ), g = t / (1 + t), back = (1 - t) / (1 + t);
		for ( int c = 0; c < x.Length; c++ ) { var row = x[c]; int z = stages * 2 * x.Length + c; float s = m.Z[z]; for ( int i = 0; i < Step; i++ ) { float v = row[i], y = g * v + s; s = g * v + back * y; row[i] = y; } m.Z[z] = s; }
	}

	/// <summary>The next moments, a row for each of <see cref="SoundGraph.Around"/>, a whole number of steps, faded for the distance but not yet as loud as the patch says (<see cref="SoundGraph.Loudness"/>).</summary>
	/// <param name="plainTo">rows for the outputs without EnableHdr, kept apart from the rest when there is no <see cref="Window"/> (a one-shot made
	/// whole ahead: the window is put on the rest as it is played); null: all into <paramref name="to"/></param>
	public int Read( short[][] to, int count, short[][] plainTo = null )
	{
		if ( Keep && !kept )
		{
			kept = true;
			shelf.Keep( this, graph.Nodes.Where( n => n.Kind == "Sampler" ).Select( n => n.Wave ).Concat( graph.Nodes.Where( n => n.Kind == "WaveSwitcher" ).SelectMany( n => n.Waves ) ).Concat( graph.Assets.Values ) );
		}
		if ( plainTo is not null && plain is null ) (plain, p1, p2) = (Enumerable.Range( 0, mix.Length ).Select( _ => new float[Step] ).ToArray(), new float[mix.Length], new float[mix.Length]);
		var apart = plainTo is not null ? plain : mix;
		int done = 0; float power = 0; int steps = 0; Loudest = -1000;
		for ( ; done + Step <= count; done += Step )
		{
			Think(); if ( Watch != 0 ) watched[made % watched.Length] = Gives.GetValueOrDefault( Watch ); made++; foreach ( var row in mix ) Array.Clear( row ); if ( plain is not null ) foreach ( var row in plain ) Array.Clear( row ); finished.Clear();
			float stepPower = 0, stepLevel = -1000, stepBaked = 0, stepPlain = -1000; bool stepBypass = false;
			foreach ( var v in buffers ) foreach ( var row in v ) Array.Clear( row ); foreach ( var side in sides.Values ) Array.Clear( side );
			for ( int v = buffers.Length - 1; v >= 0; v-- )
			{
				var x = buffers[v];
				foreach ( var job in graph.Voices[v].Jobs ) switch ( job.Work )
				{
					case SoundGraph.Work.Play: Play( job.Part, x ); break;
					case SoundGraph.Work.Filter: Filter( job.Part, x, v, job.Slot ); break;
					case SoundGraph.Work.Send:
					{
						float g = job.Part is null ? 1 : Of( job.Part, "Amplitude", 1 );
						if ( job.Slot > 0 && sides.TryGetValue( (job.To, job.Slot), out var side ) ) { foreach ( var row in x ) for ( int i = 0; i < Step; i++ ) side[i] += row[i] * g; break; }
						var y = buffers[job.To]; int some = job.Channels > 0 ? job.Channels : x.Length;
						for ( int c = 0; c < y.Length; c++ ) { int from = job.FirstChannel + c % some; if ( from >= x.Length || c >= some && some > 1 ) continue; var (a, b) = (x[from], y[c]); for ( int i = 0; i < Step; i++ ) b[i] += a[i] * g; }
						break;
					}
					case SoundGraph.Work.Output:
					{
						// how loud: its gain and fade, its mix group, and with EnableHdr its patch's Loudness placed in the window (HdrWindow);
						// its VuMeter reads what comes into it, in decibels of full scale (-640 for nothing)
						var part = job.Part; bool flat = part.Kind == "FlatOutput"; var m = memory[part]; int mine = -1; if ( Spots is not null ) mine = Array.FindIndex( Spots, s => s.Output == part ); var spot = mine >= 0 ? Spots[mine] : null;
						if ( spot is not null ) Dull( spot, part.Cutoff( spot.At, spot.Walls ), x );
						float fade = part.Fade( spot?.At ?? distance ), baked = part.Gain + MixGain + fade, peak = 0, gain;
						foreach ( var row in x ) for ( int i = 0; i < Step; i++ ) peak = MathF.Max( peak, MathF.Abs( row[i] ) );
						float vu = peak > 0 ? MathF.Max( 20 * MathF.Log10( peak / 32768f ), -640 ) : -640;
						if ( part.Hdr )
						{
							float own = MathF.Max( 0, graph.Loudness + part.Gain + MixGain ), level = MathF.Max( 0, own + fade + MathF.Max( 0, vu ) ); bool bypass = Of( part, "BypassHeadroom" ) >= 0.5f;
							gain = Window is { } w ? w.Gain( level, bypass ) : MathF.Pow( 10, baked / 20 );
							if ( peak > 0 ) stepPower += MathF.Pow( 10, (own + fade + vu) / 10 );
							if ( level > stepLevel ) (stepLevel, stepBaked, stepBypass) = (level, baked, bypass);
						}
						else { gain = MathF.Pow( 10, baked / 20 ); stepPlain = MathF.Max( stepPlain, fade ); }
						// all around, channel by channel; one that stands somewhere goes into all there are
						float g = Level * gain / (flat ? 1 : spot is not null ? x.Length : x.Length * MathF.Sqrt( mix.Length )), was = m.Set ? m.Value : g; (m.Value, m.Set) = (g, true);
						var into = part.Hdr ? mix : apart;
						for ( int o = 0; o < into.Length; o++ ) for ( int c = 0; c < x.Length; c++ ) { if ( flat && c != o || spot is not null && o != mine ) continue; var (row, sum) = (x[c], into[o]); for ( int i = 0; i < Step; i++ ) sum[i] += row[i] * (was + (g - was) * i / Step); }
						break;
					}
				}
			}
			// what the window is told of this step, and what it is held against: the loudest output with EnableHdr, or the window's top less the fade of one without
			power += stepPower; steps++; Loudest = MathF.Max( Loudest, MathF.Max( stepLevel, stepPlain > -1000 ? (Window?.Top ?? 80) + stepPlain : -1000 ) );
			Steps?.Add( new( stepLevel, stepBaked, stepPower, stepPlain, stepBypass ) );
			// a recording that has ended is heard of in the next step, where the patch sends that round
			foreach ( var n in finished ) if ( n.Ports.TryGetValue( "Finished", out var end ) && end.From >= 0 )
				foreach ( var e in graph.Nodes.Where( s => s.Kind == "Send" ).SelectMany( s => s.Parts ) ) if ( e.Event && e.Ports.TryGetValue( "In", out var heard ) && heard.From == end.From ) { coming.Add( e.Hash ); Sent.Add( e.Hash ); }
			for ( int o = 0; o < mix.Length; o++ )
			{
				var row = mix[o]; if ( Cut < 20000 ) { float q = 1 - MathF.Exp( -MathF.Tau * Cut / Rate ), a = o1[o], b = o2[o]; for ( int i = 0; i < Step; i++ ) { a += (row[i] - a) * q; b += (a - b) * q; row[i] = b; } (o1[o], o2[o]) = (a, b); }
				var into = to[o]; for ( int i = 0; i < Step; i++ ) into[done + i] = (short)Math.Clamp( row[i], -32768, 32767 );
				if ( plainTo is null ) continue;
				row = plain[o]; if ( Cut < 20000 ) { float q = 1 - MathF.Exp( -MathF.Tau * Cut / Rate ), a = p1[o], b = p2[o]; for ( int i = 0; i < Step; i++ ) { a += (row[i] - a) * q; b += (a - b) * q; row[i] = b; } (p1[o], p2[o]) = (a, b); }
				into = plainTo[o]; for ( int i = 0; i < Step; i++ ) into[done + i] = (short)Math.Clamp( row[i], -32768, 32767 );
			}
		}
		Power = steps > 0 ? power / steps : 0;
		return done;
	}
	float[][] plain; float[] p1, p2;

	/// <summary>The low pass at the end of an output (its LowPassPlugin). Second order without resonance, as the patches' own filters: ours, the plugin's kind is not traced.</summary>
	static void Dull( Spot s, float hertz, float[][] x )
	{
		if ( hertz < 1 ) { foreach ( var row in x ) Array.Clear( row ); Array.Clear( s.Z ); return; }
		float w = MathF.Tau * MathF.Min( hertz, Rate * 0.45f ) / Rate, cos = MathF.Cos( w ), alpha = MathF.Sin( w ) / MathF.Sqrt( 2 ), a0 = 1 + alpha, b0 = (1 - cos) / 2 / a0, b1 = (1 - cos) / a0, a1 = -2 * cos / a0, a2 = (1 - alpha) / a0; bool open = hertz > 20000;
		for ( int c = 0; c < x.Length && c < 4; c++ )
		{
			// all open it runs along unheard, so that it is in step when it closes
			var row = x[c]; float p = s.Z[c * 2], q = s.Z[c * 2 + 1];
			for ( int i = 0; i < Step; i++ ) { float v = row[i], y = b0 * v + p; p = b1 * v - a1 * y + q; q = b0 * v - a2 * y; if ( !open ) row[i] = y; }
			(s.Z[c * 2], s.Z[c * 2 + 1]) = (p, q);
		}
	}

	/// <summary>
	/// The HDR window it plays in (<see cref="HdrWindow"/>), read as each step is made: its outputs with EnableHdr are as loud as the
	/// window places them. Null: they are only as loud as their gain and fade say, and the window is put on them as they are played
	/// (<see cref="Steps"/>).
	/// </summary>
	public HdrWindow Window;
	/// <summary>Decibels its mix group is turned up or down by: the room mixer's outdoor groups.</summary>
	public float MixGain;
	/// <summary>
	/// What the last <see cref="Read"/> made, for the window: the power of its outputs with EnableHdr (10^(level / 10) with what their
	/// VuMeters read, the mean over its steps), and its loudest level against the window's bottom, decibels (one without EnableHdr: the
	/// window's top and its fade). Under the bottom for <see cref="HdrWindow.SuspendAfter"/> seconds, it is suspended.
	/// </summary>
	public float Power, Loudest = -1000;
	/// <summary>
	/// For a one-shot made whole ahead, when not null: a row for every step made, so that the window can be put on it as it is played: the
	/// level of its loudest output with EnableHdr (-1000: none) and what of it was made already (gain, mix group and fade, decibels), the
	/// power, the fade of its loudest output without EnableHdr (-1000: none), and whether the loudest leaves the headroom out.
	/// </summary>
	public List<HdrStep> Steps;
	public readonly record struct HdrStep( float Level, float Baked, float Power, float Plain, bool Bypass );
}
