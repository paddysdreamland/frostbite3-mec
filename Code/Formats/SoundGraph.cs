using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Frostbite3.Formats;

/// <summary>
/// A sound patch that works itself out as it plays: a graph of small sums, conditions and events that decide pitch, loudness,
/// filters and when a recording starts, and a table of voices that says which recording runs through which filter to which
/// output. Both are the data's; <see cref="SoundGraphVoice"/> runs them. Null from <see cref="Read"/> if a patch has a part not
/// known here. Camera shake, rumble and reverb are left out.
/// </summary>
public sealed class SoundGraph
{
	public readonly record struct Port( float Number, int From );

	/// <summary>A node, or one entry of a node that has several.</summary>
	public sealed class Part
	{
		public string Kind; public int Index; public readonly Dictionary<string, Port> Ports = new(); public List<Part> Parts = new();
		public string Operation, Wave; public string[] Waves = []; public float[] Numbers = []; public float A, B, Amount, CrossFade, Gain; public bool Looping, RandomStart, Bent, Event, Shuffled, Wraps; public uint Hash;
		/// <summary>A sampler's LeadOut (0 none, 1 normal, 2 relative) and InstantRelease: how a release ends its play (SoundGraphVoice.Trigger).</summary>
		public int LeadOut; public bool InstantRelease;
		/// <summary>The node's own guid, for the settings a patch configuration gives it.</summary>
		public Guid Instance;
		/// <summary>Angles in degrees; a timer that goes on; what a condition gives either way; what a range mapper gives outside its ranges; a filter's order.</summary>
		public bool Degrees, Repeating, HasDefault, Updates; public float IfTrue = 1, IfFalse, Default; public int Order = 2;
		/// <summary>A gun and what its bullets do: theirs end at twenty metres and nine decibels, with a layer of its own for a hundred metres and more. They go on as they end.</summary>
		public bool Carries;
		public (float Metres, float Decibels, float Slope)[] Curve = []; public (float From, float To, float Value)[] Ranges = [];
		/// <summary>
		/// An output's place in the HDR window (EnableHdr, <see cref="HdrWindow"/>): with it the patch's Loudness counts and the window turns it
		/// up or down; without it, it is as loud as its Gain and its fade say. A patch configuration can set it otherwise.
		/// </summary>
		public bool Hdr;
		/// <summary>An output's MinDistance: its fade begins this many metres out (the game reads its curve at the distance less this).</summary>
		public float MinDistance;
		/// <summary>An output's name; and for an entry of a node that measures something of an output (its distance, the angle to it), that output's index.</summary>
		public string Called; public int Of = -1;
		/// <summary>An output's HFDampingDistance and HFDampingObstruction: how much of what is far off, and of what stands behind something, is dulled (<see cref="Cutoff"/>).</summary>
		public float DampDistance, DampWalls;
		/// <summary>What an output sends to the reverb, decibels against what it plays (ReverbMode PostGain), and what is added to that by distance.</summary>
		public float ReverbGain; public (float Metres, float Decibels, float Slope)[] ReverbCurve = [];

		/// <summary>
		/// Hertz an output lets through (traced in the user's dump, 0x14302e240, 0x1430233d0, 0x143023500, 2026-12-25). Walls and distance never make a
		/// sound quieter in the game, they only dull it: this many hertz at most, the lower of the two.
		/// <paramref name="walls"/> 0 (nothing in between) to 1: from 24,000 down to 500 by a power of ten, for a damping of 1. One of more than 1
		/// ends below nothing: silent. Distance: open up to 5 metres, from there down with one over it.
		/// HFDampingOcclusion is 0 in the patches that use this and is left out.
		/// </summary>
		public float Cutoff( float metres, float walls )
		{
			const float Open = 24000, Shut = 500; float cut = Open;
			if ( DampWalls > 0 ) { float low = Open - (Open - Shut) * DampWalls; cut = Math.Clamp( low + (MathF.Pow( 10, 2 * (1 - Math.Clamp( walls, 0, 1 )) ) - 1) / 99 * (Open - low), low, Open ); }
			if ( cut > 0 && DampDistance > 0 && metres > 0 ) { float low = Open - (Open - Shut) * DampDistance; cut = MathF.Min( cut, (low * 200 - Open * 5) / 200 + (Open - low) * 5.12821f / MathF.Max( metres, 5 ) ); }
			return Math.Clamp( cut, 0, Open );
		}

		/// <summary>How much of what it plays goes to the reverb at a distance, as a share.</summary>
		public float ReverbSend( float metres ) => MathF.Pow( 10, (ReverbGain + (ReverbCurve.Length > 0 ? HdrWindow.Curve( ReverbCurve, metres ) : 0)) / 20 );

		/// <summary>
		/// Decibels at a distance: the curve read from <see cref="MinDistance"/> on. What comes after the last point is in no data. Most curves end in silence. Of the others, those that run
		/// to the edge of the graph, 100 metres (roads, boats, monorails), go on at their last slope. One that stops well before, the
		/// drones' at 35 metres and -21 dB, is meant to end: it is gone 20 metres on. And such a curve is taken twice as steep, so a drone falls silent
		/// at 27 metres: by the ear of the user, who knows the game (2026-12-17). What the data leaves out that would explain it is not known.
		/// (The game's own reading, 2026-12-22: past the last point a Spline curve goes on at that point's slope, whatever it is; the patch's
		/// Radius is not read yet, nor whether it keeps far sounds from starting. The two rules above are still ours.)
		/// </summary>
		public float Fade( float metres )
		{
			var c = Curve; if ( c.Length == 0 ) return 0; metres = MathF.Max( 0, metres - MinDistance ); if ( c[^1].Metres < 95 && !Carries ) metres *= 2; if ( metres <= c[0].Metres ) return c[0].Decibels;
			for ( int i = 1; i < c.Length; i++ )
			{
				if ( metres > c[i].Metres ) continue;
				var (a, b) = (c[i - 1], c[i]); float w = b.Metres - a.Metres, t = (metres - a.Metres) / w, t2 = t * t, t3 = t2 * t;
				return (2 * t3 - 3 * t2 + 1) * a.Decibels + (t3 - 2 * t2 + t) * w * a.Slope + (3 * t2 - 2 * t3) * b.Decibels + (t3 - t2) * w * b.Slope;
			}
			float on = metres - c[^1].Metres, level = c[^1].Decibels + on * MathF.Min( c[^1].Slope, 0 );
			return c[^1].Metres >= 95 || Carries ? level : on < 20 ? level - 60 * on / 20 : -200;
		}
	}

	public enum Work { Play, Filter, Send, Output }

	/// <summary>One thing a voice does to its sound. A send goes to a lower voice, with some of its channels only if it says so.</summary>
	/// <param name="Slot">a filter's own place in its voice; for a send, the place in the other voice it goes into: past the first it feeds a plugin's second input (a compressor's sidechain)</param>
	public readonly record struct Job( Work Work, Part Part, int To = 0, int FirstChannel = 0, int Channels = 0, int Slot = 0 );

	public string Name; public float Loudness = 60, Doppler; public bool Outdoor; public int Values;
	/// <summary>The group its instances are counted in, and how many of them are heard (SoundScopeData); null: none.</summary>
	public SoundScope Scope;
	/// <summary>How many channels it has around the listener (FlatOutput), each a direction of its own; 1 for one that stands somewhere.</summary>
	public int Around = 1;
	public readonly List<Part> Nodes = new(); public (int Channels, List<Job> Jobs)[] Voices = [];
	public IEnumerable<Part> Outputs => Voices.SelectMany( v => v.Jobs ).Where( j => j.Work == Work.Output ).Select( j => j.Part );

	/// <summary>How loud it can be at a distance, for telling what is worth playing: 1 is 60 decibels.</summary>
	public float Reach( float metres ) => MathF.Pow( 10, (Loudness - 60 + Outputs.Max( o => o.Gain + o.Fade( metres ) )) / 20 );

	/// <summary>Whether any of its outputs is placed in the HDR window, and whether any is not.</summary>
	public bool AnyHdr => Outputs.Any( o => o.Hdr );
	public bool AnyPlain => Outputs.Any( o => !o.Hdr );

	public static uint Id( string name ) { uint h = 5381; foreach ( var c in name ) h = (h * 33) ^ (byte)c; return h; }
	public static readonly uint Start = Id( "Start" ), Stop = Id( "Stop" );
	/// <summary>Where it is, asked by those that sound otherwise under a roof: 1 is inside. Not a parameter of theirs, so it has a name of ours.</summary>
	public static readonly uint Area = Id( "AreaType" );

	static readonly HashSet<string> Known = new()
	{
		"Receive", "Send", "Physics", "ScaleClamp", "Lfo", "NumberGenerator", "SimpleTransform", "MultipleTransform", "ParameterFilterLp", "ParameterFilterLinear", "Delta", "Condition",
		"EventGate", "LogicalExpression", "WaveSwitcher", "ValueSelector", "Adsr", "MultiCrossfader", "MixerReceive", "Route", "Sampler", "DivisibleLoopPlayer",
		"HighPassIir2", "LowPassIir2", "PeakingIir2", "Delay", "Gain", "ConeOutput", "DirectOutput", "FlatOutput", "MixerSend", "MinMax", "RangeMapper", "VuMeter",
		"EventSwitcher", "SimpleValueSelector", "Timer", "KeepAlive", "DeMux", "ObjectOutput", "AreaType", "SequenceGenerator", "Switcher", "Crossfader2",
		"Saturation", "Orientation", "EventSequencer", "SinePlayer", "ConditionValue", "DistortionClip", "LowPassButterworth", "Compressor",
		"ValueCache", "ListenerAreaType",
	};

	/// <summary>Recordings a patch is given from outside, by the hash of the parameter: one patch for whatever falls down, and which thing it is comes with it (SoundPatchConfigurationAsset).</summary>
	public readonly Dictionary<uint, string> Assets = new();

	/// <summary>A plain number of any kind; 0 for anything else. Some nodes keep theirs as whole numbers (SequenceGenerator Min/Max): read as floats only, the club's bar counters stood at 0 for ever (fixed 2026-12-18).</summary>
	static float Number( object v ) => v is float or double or int or uint or short or ushort or long or byte ? Convert.ToSingle( v ) : 0;

	public static SoundGraph Read( FrostbiteFileSystem fs, string name )
	{
		if ( fs.ReadEbx( name )?.Root is { Type: "SoundPatchConfigurationAsset" } way )
		{
			string File( object o ) => o is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null; var own = fs.ReadEbx( name );
			if ( File( way["Sound"] ) is not { } common || common == name || Read( fs, common ) is not { } made ) return null; if ( way.Get<float>( "Loudness" ) is > 0 and var loud ) made.Loudness = loud;
			foreach ( var c in way.List( "ParameterConfigs" ).Select( own.Resolve ) ) if ( c?.Type == "AudioGraphAssetParameterConfigData" && File( c["Asset"] ) is { } wave ) made.Assets[unchecked( (uint)Convert.ToInt64( c["NameHash"] ) )] = wave;
			// the recordings one switcher chooses from: the propaganda of each district through the one speaker patch
			foreach ( var c in way.List( "NodeConfigs" ).Select( own.Resolve ) )
				if ( c?.Type == "WaveSwitcherNodeConfigData" && c["Node"] is EbxPointer { Kind: EbxPointerKind.External } node && made.Nodes.FirstOrDefault( n => n.Instance == node.InstanceGuid ) is { } switcher )
					switcher.Waves = c.List( "Waves" ).Select( File ).Where( x => x is not null ).ToArray();
			// an output's settings, as the configuration has them: its gain, its place in the HDR window, where its fade begins, and its curve if it has one
			foreach ( var c in way.List( "NodeConfigs" ).Select( own.Resolve ) )
				if ( c?.Type?.EndsWith( "OutputNodeConfigData" ) == true && c["Node"] is EbxPointer { Kind: EbxPointerKind.External } node && made.Nodes.FirstOrDefault( n => n.Instance == node.InstanceGuid ) is { } output )
				{
					output.Gain = c.Get<float>( "Gain" ); output.Hdr = c.Get<bool>( "EnableHdr" ); output.MinDistance = c.Get<float>( "MinDistance" ); (output.DampDistance, output.DampWalls) = (c.Get<float>( "HFDampingDistance" ), c.Get<float>( "HFDampingObstruction" ));
					if ( c["AttenuationCurve"] is EbxObject curve && curve.List( "Points" ).OfType<EbxObject>().Select( q => (q.Get<float>( "X" ), q.Get<float>( "Y" ), q.Get<float>( "K" )) ).OrderBy( q => q.Item1 ).ToArray() is { Length: > 0 } points ) output.Curve = points;
				}
			return made;
		}
		if ( fs.ReadEbx( name ) is not { Root: { Type: "SoundPatchAsset" } root } p || p.Resolve( root["Graph"] ) is not { } graph ) return null;
		var g = new SoundGraph { Name = name[(name.LastIndexOf( '/' ) + 1)..], Loudness = root.Get<float>( "Loudness", 60 ), Doppler = root.Get<float>( "DopplerFactor" ), Scope = SoundScope.Of( fs, root["Scope"] ) };
		string Named( object o ) => o is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;

		bool carries = name.Contains( "/weapons/" ) || name.Contains( "/bulletimpacts/" );
		Part Of( EbxObject n )
		{
			var r = new Part
			{
				Carries = carries,
				Kind = n.Type.Replace( "NodeData", "" ), Index = n.Index, Operation = n["Operation"]?.ToString() ?? n["Condition"]?.ToString() ?? "",
				A = Number( n["Min"] ), B = Number( n["Max"] ), CrossFade = n.Get<float>( "CrossFadeLength" ), Gain = n.Get<float>( "Gain" ), Looping = n.Get<bool>( "Looping" ), LeadOut = n["LeadOut"] is IConvertible leadOut ? Convert.ToInt32( leadOut ) : 0, InstantRelease = n.Get<bool>( "InstantRelease" ),
				RandomStart = n["OffsetType"]?.ToString() == "OffsetMode_Randomized" || n.Get<bool>( "StartAtRandomValue" ) || n.Get<bool>( "RandomStartIndex" ), Wave = Named( n["Wave"] ), Bent = n["PitchSource"] is EbxPointer { Kind: EbxPointerKind.Internal },
				Shuffled = n.Get<bool>( "IsRandom" ), Wraps = n.Get<bool>( "WrapValue" ), Instance = n.InstanceGuid, Degrees = n["AngleUnit"]?.ToString() == "AngleUnit_Degrees", Repeating = n["Mode"]?.ToString() == "TimerMode_Repeating", Updates = n.Get<bool>( "UpdateValueOnEvents" ),
				IfTrue = n.Get<float>( "ValueIfTrue", 1 ), IfFalse = n.Get<float>( "ValueIfFalse" ), Default = n.Get<float>( "DefaultOutputValue" ), HasDefault = n.Get<bool>( "DefaultOutputValueEnabled" ), Order = n["Order"] is IConvertible order ? Convert.ToInt32( order ) : 2,
			};
			if ( n["CaseValue"] is { } c && c is not EbxObject ) r.Amount = Convert.ToSingle( c );
			if ( r.Kind == "EventSwitcherEntry" ) r.Amount = Convert.ToSingle( n["Value"] ?? 0 ); if ( n.Fields.ContainsKey( "OutValues" ) ) r.Numbers = n.List( "OutValues" ).Select( Convert.ToSingle ).ToArray();
			if ( n.Fields.ContainsKey( "Waves" ) ) r.Waves = n.List( "Waves" ).Select( Named ).Where( x => x is not null ).ToArray();
			foreach ( var f in n.Fields )
			{
				if ( f.Value is EbxObject o && o.Fields.ContainsKey( "IsConnected" ) )
				{
					int from = o.Get<bool>( "IsConnected" ) ? Convert.ToInt32( o["ValueIndex"] ) : -1; g.Values = Math.Max( g.Values, from + 1 );
					r.Ports[f.Key] = new( Convert.ToSingle( o["UnconnectedValue"] ), from );
				}
				else if ( f.Value is float or double or int or uint or short or ushort or long or byte ) r.Ports.TryAdd( f.Key, new( Number( f.Value ), -1 ) );   // whole numbers too: a sequence generator counts to an int
			}
			// events and parameters go by the hash of their name
			if ( r.Kind is "ReceiveEntry" or "SendEntry" && (p.Resolve( n["Source"] ) ?? p.Resolve( n["Target"] )) is { } named && named["NameHash"] is { } hash )
				(r.Hash, r.Event, r.Amount) = (unchecked( (uint)Convert.ToInt64( hash ) ), named.Type == "AudioGraphEvent", Convert.ToSingle( named["DefaultValue"] ?? 0 ));
			// what a mixer sends has to be given to the voice by that name: they run elsewhere, and most only in missions
			if ( r.Kind == "MixerReceiveEntry" && n["Source"] is EbxPointer { Kind: EbxPointerKind.External } sent ) r.Hash = unchecked( (uint)Convert.ToInt64( fs.ReadEbx( sent.FileGuid )?.Objects.FirstOrDefault( o => o?.InstanceGuid == sent.InstanceGuid )?["NameHash"] ?? 0 ) );
			if ( r.Kind == "RangeMapper" ) r.Ranges = n.List( "Ranges" ).OfType<EbxObject>().Select( q => (q.Get<float>( "RangeStart" ), q.Get<float>( "RangeEnd" ), q.Get<float>( "OutputValue" )) ).ToArray();
			if ( n["AttenuationCurve"] is EbxObject curve ) r.Curve = curve.List( "Points" ).OfType<EbxObject>().Select( q => (q.Get<float>( "X" ), q.Get<float>( "Y" ), q.Get<float>( "K" )) ).OrderBy( q => q.Item1 ).ToArray();
			if ( n.Type.EndsWith( "OutputNodeData" ) )
			{
				(r.Hdr, r.MinDistance) = (n.Get<bool>( "EnableHdr" ), n.Get<float>( "MinDistance" )); (r.Called, r.DampDistance, r.DampWalls, r.ReverbGain) = (n["OutputName"]?.ToString(), n.Get<float>( "HFDampingDistance" ), n.Get<float>( "HFDampingObstruction" ), n.Get<float>( "ReverbGain" ));
				if ( n["ReverbAttenuationCurve"] is EbxObject wet ) r.ReverbCurve = wet.List( "Points" ).OfType<EbxObject>().Select( q => (q.Get<float>( "X" ), q.Get<float>( "Y" ), q.Get<float>( "K" )) ).OrderBy( q => q.Item1 ).ToArray();
			}
			else if ( n["Output"] is EbxPointer measured && p.Resolve( measured ) is { } about ) r.Of = about.Index;
			foreach ( var list in new[] { "Entries", "Transforms", "Deltas", "Conditions", "Inputs", "CrossfaderGroups", "Routes", "Outputs", "OutEvents" } )
				r.Parts.AddRange( n.List( list ).Select( x => p.Resolve( x ) ?? x as EbxObject ).Where( x => x is not null ).Select( Of ) );
			return r;
		}

		foreach ( var n in graph.List( "Nodes" ).Select( p.Resolve ).Where( n => n is not null ) )
		{
			var part = Of( n ); if ( !Known.Contains( part.Kind ) && !fs.Profile.AudioNodes.Contains( part.Kind ) ) return null; g.Nodes.Add( part );
			if ( part.Kind is "ConeOutput" or "FlatOutput" ) g.Outdoor |= AmbientSound.Outdoors( fs, n["MixGroup"] );
		}
		return g.Wire( p, graph ) ? g : null;
	}

	/// <summary>What each voice does in which order: every plugin of one is written down with the node it belongs to.</summary>
	bool Wire( EbxPartition p, EbxObject graph )
	{
		var owner = new Dictionary<(int, int), (Part Part, string Role)>();
		void Find( object v, string role, Part part )
		{
			if ( v is EbxObject o )
			{
				if ( !o.Fields.ContainsKey( "PluginIndex" ) || !o.Fields.ContainsKey( "VoiceIndex" ) ) { foreach ( var f in o.Fields ) Find( f.Value, role + "." + f.Key, part ); return; }
				if ( o.Get<bool>( "IsValid", true ) ) owner[(Convert.ToInt32( o["VoiceIndex"] ), Convert.ToInt32( o["PluginIndex"] ))] = (part, role);
			}
			else if ( v is List<object> l ) for ( int i = 0; i < l.Count; i++ ) Find( l[i], role + i, part );
		}
		foreach ( var part in Nodes.Concat( Nodes.SelectMany( n => n.Parts ) ).Where( n => n.Index >= 0 ) ) foreach ( var f in p.Objects[part.Index].Fields ) if ( f.Key.Contains( "Plugin" ) ) Find( f.Value, f.Key, part );

		if ( graph["Info"] is not EbxObject info ) return false;
		var joins = info.List( "Connections" ).OfType<EbxObject>().ToList(); var picks = info.List( "ConnectionParams" ).OfType<EbxObject>().Select( x => Convert.ToInt32( x["Value"] ) ).ToArray(); var voices = new List<(int, List<Job>)>();
		foreach ( var v in info.List( "Voices" ).OfType<EbxObject>() )
		{
			var jobs = new List<Job>(); var plugins = v.List( "Plugins" ).OfType<EbxObject>().ToList(); int number = voices.Count;
			for ( int i = 0; i < plugins.Count; i++ )
			{
				var (part, role) = owner.GetValueOrDefault( (number, i) ); int join = Convert.ToInt32( plugins[i]["ConnectionIndex"] ) - 1;
				if ( part is not null && role.Contains( "SndPlayer" ) ) { if ( role.Contains( "Plugins0" ) ) jobs.Add( new( Work.Play, part ) ); }   // a second player is for fading one piece into the next
				else if ( part is not null && role.Contains( "MainSend" ) ) jobs.Add( new( Work.Output, part ) );
				else if ( part is not null && (role == "Plugin" && part.Kind != "RouteEntry" || role == "SaturationPlugin") ) jobs.Add( new( Work.Filter, part, Slot: i ) );
				else if ( join >= 0 && join < joins.Count && joins[join]["Context"] is not EbxPointer { Kind: EbxPointerKind.External } && (part is null || part.Kind == "RouteEntry") )
				{
					int to = Convert.ToInt32( joins[join]["VoiceIndex"] ), first = Convert.ToInt32( joins[join]["ConnectionParamBaseIndex"] ); if ( to >= number ) return false;
					bool some = Convert.ToInt32( joins[join]["SignalIndexAndConnectionInfo"] ) >> 5 >= 3 && first + 2 < picks.Length;   // three numbers: from which channel, to which, how many
					jobs.Add( new( Work.Send, part, to, some ? picks[first] : 0, some ? picks[first + 2] : 0, Convert.ToInt32( joins[join]["PluginIndex"] ) ) );
				}
			}
			voices.Add( (plugins.Count > 0 ? Math.Clamp( Convert.ToInt32( plugins[0]["OutputChannelCount"] ), 1, 4 ) : 1, jobs) );
		}
		Voices = voices.ToArray(); foreach ( var (channels, jobs) in Voices ) if ( jobs.Any( j => j.Work == Work.Output && j.Part.Kind == "FlatOutput" ) ) Around = channels;
		return Outputs.Any();
	}
}

/// <summary>
/// The recordings the graphs play, each decoded once and shared. Forty takes are kept, and besides them every take of a voice that keeps its
/// own (<see cref="SoundGraphVoice.Keep"/>: the club, a speaker, a traffic lane) for as long as it plays: before 2026-12-19 the city's forty
/// were gone again by the club's next drop, and its shout waited to be decoded.
/// </summary>
public sealed class SoundShelf( FrostbiteFileSystem fs, Func<Func<SoundSamples>, Task<SoundSamples>> run )
{
	readonly Dictionary<string, SoundPieces> open = new(); readonly Dictionary<(string, int), Task<SoundSamples>> pieces = new(); readonly List<(string Wave, int Piece)> order = new();
	readonly List<(WeakReference<SoundGraphVoice> Voice, HashSet<string> Waves)> keepers = new();
	public Func<Func<SoundSamples>, Task<SoundSamples>> Run => run;

	public SoundPieces Open( string wave ) { if ( !open.TryGetValue( wave, out var p ) ) open[wave] = p = Sounds.Open( fs, wave ); return p; }

	/// <summary>One segment of a take (<see cref="SoundPieces.Start"/>); of a take with one segment, the take.</summary>
	public Task<SoundSamples> Segment( string wave, int take, int segment )
	{
		if ( Open( wave ) is not { } from || take < 0 || take >= from.Count ) return Task.FromResult<SoundSamples>( null );
		if ( from.Segments( take ) <= 1 ) return Piece( wave, take );
		int key = 0x10000 + take * 256 + segment;
		if ( pieces.TryGetValue( (wave, key), out var known ) ) return known;
		if ( order.Count >= 40 ) Spare();
		order.Add( (wave, key) ); return pieces[(wave, key)] = run( () => from.ReadSegment( take, segment ) );
	}

	public Task<SoundSamples> Piece( string wave, int piece )
	{
		if ( pieces.TryGetValue( (wave, piece), out var known ) ) return known;
		if ( Open( wave ) is not { } from ) return Task.FromResult<SoundSamples>( null );
		if ( order.Count >= 40 ) Spare();   // car horns alone are 114
		order.Add( (wave, piece) ); return pieces[(wave, piece)] = run( () => from.Read( piece ) );
	}

	/// <summary>The oldest takes no playing voice keeps go, down to forty of them; a lasting voice keeps its own until it has ended.</summary>
	void Spare()
	{
		keepers.RemoveAll( k => !k.Voice.TryGetTarget( out var v ) || v.Over && (!v.Lasting || v.Ended) );
		var kept = new HashSet<string>( keepers.SelectMany( k => k.Waves ) ); int spare = order.Count( o => !kept.Contains( o.Wave ) ) - 39;
		for ( int i = 0; i < order.Count && spare > 0; ) if ( kept.Contains( order[i].Wave ) ) i++; else { pieces.Remove( order[i] ); order.RemoveAt( i ); spare--; }
	}

	/// <summary>Every take of these recordings, decoding from now on, kept for as long as the voice plays.</summary>
	public void Keep( SoundGraphVoice voice, IEnumerable<string> waves )
	{
		var mine = waves.Where( w => w is not null && Open( w ) is { Count: > 0 } ).ToHashSet(); keepers.Add( (new( voice ), mine) );
		foreach ( var w in mine ) for ( int i = 0; i < open[w].Count; i++ ) if ( open[w].Segments( i ) <= 1 ) Piece( w, i ); else for ( int k = 0; k < open[w].Segments( i ); k++ ) Segment( w, i, k );
	}

	/// <summary>
	/// Which take of a wave plays next: the one the patch names (a sampler's Variation, counted from 1: the six wired in the game name 1 to 5,
	/// and a wave with a single take is named 1), else as the wave says (<see cref="SoundPieces.Selection"/>). Sequential: one after the other.
	/// Random: any, by Weight. Shuffle: any but the last VariationHistoryCount played, and never all of them (with fewer takes than that, all but
	/// the last one: ours). PreferAvailableVariations: of those, one not still on its way if there is one (ours: what the game counts as
	/// available is its own streaming; here a take still being decoded would start late). -1 when the wave has none.
	/// </summary>
	public int Choose( string wave, Random random, int named = 0 )
	{
		if ( Open( wave ) is not { Count: > 0 } w ) return -1;
		int pick;
		if ( named >= 1 ) pick = Math.Min( named, w.Count ) - 1;
		else if ( w.Selection == "Sequential" ) pick = w.next % w.Count;
		else
		{
			var can = Enumerable.Range( 0, w.Count ).ToList();
			if ( w.Selection == "Shuffle" ) foreach ( var gone in w.played.TakeLast( Math.Min( w.History, w.Count - 1 ) ) ) can.Remove( gone );
			if ( w.PreferAvailable && can.Where( i => !pieces.TryGetValue( (wave, i), out var t ) || t.IsCompleted ).ToList() is { Count: > 0 } here ) can = here;
			float Weight( int i ) => i < w.Weights.Length ? MathF.Max( w.Weights[i], 0 ) : 100; float sum = can.Sum( Weight );
			if ( sum <= 0 ) pick = can[random.Next( can.Count )];
			else { float at = random.NextSingle() * sum; pick = can[^1]; foreach ( var i in can ) if ( (at -= Weight( i )) < 0 ) { pick = i; break; } }
		}
		w.next = pick + 1; w.played.Add( pick ); if ( w.played.Count > 8 ) w.played.RemoveAt( 0 );
		return pick;
	}

	/// <summary>Forgets which takes were played, so that a run begins like the one before (the club window's tests).</summary>
	public void Forget() { foreach ( var w in open.Values ) if ( w is not null ) { w.played.Clear(); w.next = 0; } }
}

/// <summary>
/// A sound scope (SoundScopeData in sound/logic/audiosystem): every playing instance of every patch that names it is counted together,
/// and its strategy's stages say which of them are heard. "Closest 1" keeps the one nearest the listener: of all the propaganda speakers
/// and blimps saying something at once, only the nearest is heard. Stages read: PropertySort (Count, by distance to the listener) and
/// MaxInstances (Count, KeepOldest); others are left out. That those not heard go on silently, ready to be heard again, is ours.
/// </summary>
public sealed class SoundScope
{
	public string Name;
	public readonly List<(string Kind, int Count, bool ByDistance, bool Nearest, bool KeepOldest)> Stages = new();

	static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SoundScope> known = new();

	public static SoundScope Of( FrostbiteFileSystem fs, object pointer )
	{
		if ( pointer is not EbxPointer { Kind: EbxPointerKind.External } q ) return null;
		return known.GetOrAdd( q.InstanceGuid, _ =>
		{
			var p = fs.ReadEbx( q.FileGuid ); var scope = p?.Objects.FirstOrDefault( o => o?.InstanceGuid == q.InstanceGuid ); if ( scope is null ) return null;
			var made = new SoundScope { Name = scope["Name"]?.ToString() ?? "" };
			foreach ( var stage in p.Resolve( scope["DefaultStrategy"] )?.List( "Stages" ).Select( p.Resolve ).Where( x => x is not null ) ?? [] )
			{
				int count = stage["Count"] is IConvertible c ? Convert.ToInt32( c ) : 0;
				if ( stage.Type == "PropertySortScopeStageData" ) made.Stages.Add( ("Sort", count, stage["Property"]?.ToString() == "ScopeStageSortProperty_DistanceToListener", stage["Order"]?.ToString() != "PropertySortScopeStageOrder_Descending", false) );
				else if ( stage.Type == "MaxInstancesScopeStageData" ) made.Stages.Add( ("Max", count, false, false, stage.Get<bool>( "KeepOldest" )) );
			}
			return made;
		} );
	}
}
