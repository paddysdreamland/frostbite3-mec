using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

namespace ClubMusic;

/// <summary>
/// Changes to this window's copy of the patch, never to the game's files: sounds muted or soloed, effects bypassed, and the patch's fixed
/// numbers (inputs no other node drives) set by hand. A muted recording plays on at Amplitude 0, so it still ends and says so; a muted tone
/// and a bypassed effect are left out of their voice's chain (neither gives the patch's logic anything). The logic runs on untouched. All of
/// it is put into the patch at once, between two steps, on the thread that makes the sound (<see cref="Snapshot"/>).
/// </summary>
sealed class PatchEdits
{
	/// <summary>A recording or tone (<see cref="Makes"/>: muted or soloed) or an effect (bypassed), and the voice it is in.</summary>
	public sealed record Unit( string Key, SoundGraph.Part Part, int Voice, string Node, string Plays, bool Makes, bool Chained );

	/// <summary>One fixed number: an input no other node drives, a range of a mapper, an output value, a point of a distance curve.</summary>
	public sealed class Number { public string Key, Node, Name; public float Original; public bool Read; internal Action<float> Set; }

	public readonly List<Unit> Units = new();
	public readonly List<Number> Numbers = new();
	public readonly HashSet<string> Off = new(), Solo = new();
	public readonly Dictionary<string, float> Values = new();
	public int Count => Off.Count + Solo.Count + Values.Count;

	readonly SoundGraph graph; readonly string patch;
	readonly List<SoundGraph.Job>[] chains;
	readonly Dictionary<SoundGraph.Part, SoundGraph.Port?> amplitude = new();

	public PatchEdits( SoundGraph graph, string patch )
	{
		(this.graph, this.patch) = (graph, patch);
		chains = graph.Voices.Select( v => v.Jobs.ToList() ).ToArray();

		// every node and part by where it is in the patch: "#index" for a node, "#index/n" for its n'th part
		var where = new Dictionary<SoundGraph.Part, (string Key, string Label)>();
		foreach ( var n in graph.Nodes )
		{
			where[n] = ($"#{n.Index}", $"{n.Kind} #{n.Index}");
			for ( int i = 0; i < n.Parts.Count; i++ ) where.TryAdd( n.Parts[i], ($"#{n.Index}/{i}", $"{n.Kind} #{n.Index} › {n.Parts[i].Kind} {i}") );
		}

		for ( int pass = 0; pass < 2; pass++ )
			for ( int v = 0; v < chains.Length; v++ )
				foreach ( var j in chains[v] )
				{
					bool makes = j.Work == SoundGraph.Work.Play || j.Work == SoundGraph.Work.Filter && j.Part.Kind == "SinePlayer";
					if ( j.Work is not (SoundGraph.Work.Play or SoundGraph.Work.Filter) || makes != (pass == 0) || Units.Any( u => u.Part == j.Part ) ) continue;
					var (key, label) = where.GetValueOrDefault( j.Part, ($"?{Units.Count}", j.Part.Kind) );
					var plays = j.Part.Wave ?? (j.Part.Waves.Length > 0 ? string.Join( ", ", j.Part.Waves ) : "");
					Units.Add( new( key, j.Part, v, label, string.Join( ", ", plays.Split( ", " ).Select( w => w[(w.LastIndexOf( '/' ) + 1)..] ) ), makes, j.Work == SoundGraph.Work.Filter ) );
					if ( j.Work == SoundGraph.Work.Play ) amplitude[j.Part] = j.Part.Ports.TryGetValue( "Amplitude", out var a ) ? a : null;
				}

		// what the mount's voice reads: its source is built into this tool with it, so this cannot fall behind
		var voice = Source( "SoundGraphVoice.cs" ); var graphSource = Source( "SoundGraph.cs" );
		var read = Regex.Matches( voice, @"(?:Of|Fired|Connected)\(\s*[\w\.\[\]]+\s*,\s*""(\w+)""" ).Select( m => m.Groups[1].Value ).ToHashSet();
		bool Uses( string field ) => Regex.IsMatch( voice + graphSource, $@"\.{field}\b(?!\s*=[^=>])" );

		// grouped by kind, then in the order of the patch
		var order = graph.Nodes.SelectMany( n => n.Parts.Select( ( p, i ) => (Part: p, Node: n, Sub: i) ).Prepend( (Part: n, Node: n, Sub: -1) ) ).Where( x => where.ContainsKey( x.Part ) && (x.Sub < 0 || where[x.Part].Key.Contains( '/' )) );
		foreach ( var (part, key, label) in order.OrderBy( x => x.Node.Kind, StringComparer.Ordinal ).ThenBy( x => x.Node.Index ).ThenBy( x => x.Sub ).Select( x => (x.Part, where[x.Part].Key, where[x.Part].Label) ) )
		{
			foreach ( var (name, port) in part.Ports.Where( p => p.Value.From < 0 ).OrderBy( p => p.Key, StringComparer.Ordinal ) )
			{
				// some inputs are also kept as a plain field, which is what the voice reads for them (a number generator's Min and Max)
				var mirror = Mirror( part, name, port.Number );
				Numbers.Add( new() { Key = $"{key}:{name}", Node = label, Name = name, Original = port.Number, Read = read.Contains( name ) || mirror.Field is { } f && Uses( f ),
					Set = x => { part.Ports[name] = new( x, -1 ); mirror.Set?.Invoke( x ); } } );
			}
			for ( int i = 0; i < part.Ranges.Length; i++ )
			{
				int at = i; bool used = Uses( "Ranges" );
				Numbers.Add( new() { Key = $"{key}:Ranges[{i}].RangeStart", Node = label, Name = $"Ranges[{i}].RangeStart", Original = part.Ranges[i].From, Read = used, Set = x => { var r = part.Ranges[at]; part.Ranges[at] = (x, r.To, r.Value); } } );
				Numbers.Add( new() { Key = $"{key}:Ranges[{i}].RangeEnd", Node = label, Name = $"Ranges[{i}].RangeEnd", Original = part.Ranges[i].To, Read = used, Set = x => { var r = part.Ranges[at]; part.Ranges[at] = (r.From, x, r.Value); } } );
				Numbers.Add( new() { Key = $"{key}:Ranges[{i}].OutputValue", Node = label, Name = $"Ranges[{i}].OutputValue", Original = part.Ranges[i].Value, Read = used, Set = x => { var r = part.Ranges[at]; part.Ranges[at] = (r.From, r.To, x); } } );
			}
			for ( int i = 0; i < part.Numbers.Length; i++ )
			{
				int at = i;
				Numbers.Add( new() { Key = $"{key}:OutValues[{i}]", Node = label, Name = $"OutValues[{i}]", Original = part.Numbers[i], Read = Uses( "Numbers" ), Set = x => part.Numbers[at] = x } );
			}
			for ( int i = 0; i < part.Curve.Length; i++ )
			{
				int at = i; bool used = voice.Contains( ".Fade(" );   // the voice fades an output by its curve
				Numbers.Add( new() { Key = $"{key}:AttenuationCurve.Points[{i}].X", Node = label, Name = $"AttenuationCurve.Points[{i}].X", Original = part.Curve[i].Metres, Read = used, Set = x => { var c = part.Curve[at]; part.Curve[at] = (x, c.Decibels, c.Slope); } } );
				Numbers.Add( new() { Key = $"{key}:AttenuationCurve.Points[{i}].Y", Node = label, Name = $"AttenuationCurve.Points[{i}].Y", Original = part.Curve[i].Decibels, Read = used, Set = x => { var c = part.Curve[at]; part.Curve[at] = (c.Metres, x, c.Slope); } } );
				Numbers.Add( new() { Key = $"{key}:AttenuationCurve.Points[{i}].K", Node = label, Name = $"AttenuationCurve.Points[{i}].K", Original = part.Curve[i].Slope, Read = used, Set = x => { var c = part.Curve[at]; part.Curve[at] = (c.Metres, c.Decibels, x); } } );
			}
		}
	}

	/// <summary>The plain field <see cref="SoundGraph.Read"/> also filled from this input, if it holds the same number.</summary>
	static (string Field, Action<float> Set) Mirror( SoundGraph.Part p, string name, float was ) => name switch
	{
		"Min" when p.A == was => ("A", x => p.A = x),
		"Max" when p.B == was => ("B", x => p.B = x),
		"Gain" when p.Gain == was => ("Gain", x => p.Gain = x),
		"CrossFadeLength" when p.CrossFade == was => ("CrossFade", x => p.CrossFade = x),
		"ValueIfTrue" when p.IfTrue == was => ("IfTrue", x => p.IfTrue = x),
		"ValueIfFalse" when p.IfFalse == was => ("IfFalse", x => p.IfFalse = x),
		"DefaultOutputValue" when p.Default == was => ("Default", x => p.Default = x),
		"Order" when p.Order == (int)was => ("Order", x => p.Order = (int)MathF.Round( x )),
		"CaseValue" or "Value" when p.Amount == was => ("Amount", x => p.Amount = x),
		_ => (null, null),
	};

	static string Source( string name )
	{
		using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream( name );
		return s is null ? "" : new StreamReader( s ).ReadToEnd();
	}

	/// <summary>Whether a sound or effect is heard now (not muted, not left out by another's solo, not bypassed).</summary>
	public bool Silent( Unit u ) => Off.Contains( u.Key ) || u.Makes && Solo.Count > 0 && !Solo.Contains( u.Key );

	public void Set( Number n, float value ) { if ( value == n.Original ) Values.Remove( n.Key ); else Values[n.Key] = value; }

	public void Clear() { Off.Clear(); Solo.Clear(); Values.Clear(); }

	/// <summary>All the changes as they stand, to be put into the patch on the sound's thread.</summary>
	public Action Snapshot()
	{
		var values = new Dictionary<string, float>( Values ); var gone = Units.Where( Silent ).Select( u => u.Part ).ToHashSet();
		return () =>
		{
			foreach ( var (part, own) in amplitude ) if ( own is { } a ) part.Ports["Amplitude"] = a; else part.Ports.Remove( "Amplitude" );
			foreach ( var n in Numbers ) n.Set( values.TryGetValue( n.Key, out var v ) ? v : n.Original );
			foreach ( var part in amplitude.Keys.Where( gone.Contains ) ) part.Ports["Amplitude"] = new( 0, -1 );
			for ( int v = 0; v < chains.Length; v++ )
			{
				var chain = graph.Voices[v].Jobs; chain.Clear();
				chain.AddRange( chains[v].Where( j => j.Work != SoundGraph.Work.Filter || !gone.Contains( j.Part ) ) );
			}
		};
	}

	sealed class Saved { public string Patch { get; set; } public List<string> Off { get; set; } = new(); public List<string> Solo { get; set; } = new(); public Dictionary<string, float> Values { get; set; } = new(); }

	public void Save( string path ) => File.WriteAllText( path, JsonSerializer.Serialize( new Saved { Patch = patch, Off = Off.ToList(), Solo = Solo.ToList(), Values = new( Values ) }, new JsonSerializerOptions { WriteIndented = true } ) );

	/// <summary>Takes a saved file's changes in place of the present ones. Returns how many of them this patch has nothing for.</summary>
	public int Load( string path )
	{
		var f = JsonSerializer.Deserialize<Saved>( File.ReadAllText( path ) ) ?? new(); Clear();
		var units = Units.Select( u => u.Key ).ToHashSet(); var makers = Units.Where( u => u.Makes ).Select( u => u.Key ).ToHashSet(); var numbers = Numbers.ToDictionary( n => n.Key );
		int unknown = 0;
		foreach ( var k in f.Off ?? new() ) if ( units.Contains( k ) ) Off.Add( k ); else unknown++;
		foreach ( var k in f.Solo ?? new() ) if ( makers.Contains( k ) ) Solo.Add( k ); else unknown++;
		foreach ( var (k, v) in f.Values ?? new() ) if ( numbers.TryGetValue( k, out var n ) && float.IsFinite( v ) ) Set( n, v ); else unknown++;
		return unknown;
	}
}
