using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Mounting;
using Frostbite3.ShaderLift;

namespace Frostbite3.Base;

/// <summary>
/// Catalyst's own shaders, rebuilt on the player's machine: bytecode from the install, decompiled by the mount's DXBC
/// writer, lifted by ShaderLift (Code/ShaderLift, the same code the offline tool runs), compiled with
/// Shader.CompileAsync. Nothing of EA's ships with the mount. s&amp;box keeps a compiled result for the session only; in the
/// editor, Editor/ShaderKeeper.cs keeps it for the next one (<see cref="Restore"/>). In a game every session still compiles its own.
///
/// Most are compiled by the pack, up to 32 at once (<see cref="ShaderPack"/>): a pack takes hardly longer than one shader, since nearly all of either is
/// s&amp;box's lighting. Which shader is in which pack is fixed (<see cref="GameMount.ShaderPackTable"/>), so what s&amp;box has kept of a pack still counts next time.
/// </summary>
public static class FrostbiteShaders
{
	/// <summary>One lifted shader: the main pass, and the second pass Frostbite draws over the same mesh slot, if any.</summary>
	public sealed class Lifted
	{
		public string Leaf, RelPath, Family;
		public Shader Shader, Pass;
		public string PassKind;       // "emissive" or "edge"
		/// <summary>What each pass declares for a material to set (ShaderLift.Lifted.Textures / Params).</summary>
		public List<Tex> Textures = new(), PassTextures = new();
		public List<Param> Params = new(), PassParams = new();
		/// <summary>What each pass declares to the engine (ShaderLift.Lifted): the material has to carry it too.</summary>
		public bool Translucent, AlphaTest, PassTranslucent, PassAlphaTest;
		/// <summary>Engine flags each pass's shader text sets (BoolAttribute( name, true )), e.g. bWantsFBCopyTexture.</summary>
		public string[] EngineFlags = Array.Empty<string>(), PassEngineFlags = Array.Empty<string>();
		public List<string> Flags = new();
		public string Error;
		/// <summary>The compile was cancelled (the game context shut down, say), not refused: worth asking again.</summary>
		public bool Cancelled;
		/// <summary>Where a material finds its shader's inputs when that came in a pack; null for a shader by itself.</summary>
		public PackPlace Place, PassPlace;

		internal Drawing Main => new( Shader, Textures, Params, Translucent, AlphaTest, EngineFlags, Place );
		internal Drawing Second => Pass is null ? null : new( Pass, PassTextures, PassParams, PassTranslucent, PassAlphaTest, PassEngineFlags, PassPlace );
	}

	/// <summary>One of the times a surface is drawn: the shader for it, and all a material has to be given.</summary>
	internal sealed record Drawing( Shader Shader, List<Tex> Textures, List<Param> Params, bool Translucent, bool AlphaTest, string[] EngineFlags, PackPlace Place );

	/// <summary>Compile many shaders at once where they go together. Off, each by itself: the same pictures, slower, for comparing. It counts for shaders asked for from then on; what is on screen keeps its own.</summary>
	public static bool Packs { get; set; } = true;

	static readonly Dictionary<string, Task<Lifted>> cache = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Shaders asked for, and how many of those are finished (lifted and compiled, or failed), this session.</summary>
	public static int Requested, Finished;
	static double lastReport = double.NegativeInfinity;   // RealTime.Now of the last line; a stored RealTimeSince has 16 s steps
	static GameMount mount;
	static CatalystLiftInputs inputs;
	static Harvest harvest;

	// Compiles wait here, not in the engine's own queue: that one can't be emptied, so after a remount it first worked through
	// every shader of the mount before (160 of them on 2026-12-15, the whole city on stand-ins meanwhile), and it held on to
	// all they came from. A new generation makes the old one's waiting compiles give up.
	//
	// Whose turn it is goes by what the player has to look at meanwhile. A compile takes about ten seconds and a district asks
	// for some 200 shaders, but it wears them very unevenly: half the city is ss_object, and twenty shaders cover nine tenths
	// of it (439,291 sections counted 2026-12-16). In order of asking, a shader on one prop could hold up the walls all around.
	const int AtOnce = 2;   // one compiling, one ready to follow: s&box compiles one at a time, and what is handed over keeps its place
	const double Patience = 3;   // seconds a shader nothing is known to wear yet lets others go first
	static int generation, running, ticket;
	sealed class Waiting { public int Number; public string[] Assets; public bool Kept; public double Since; }
	static readonly List<Waiting> line = new();
	static Dictionary<string, float> wanted = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>How much of the view still waits for each shader, from <see cref="LiftedMaterials.Sweep"/>.</summary>
	public static void SetWanted( Dictionary<string, float> view ) { lock ( line ) wanted = view; }

	/// <summary>
	/// Wait for a turn to compile; false when the mount has started over meanwhile. First what an earlier session has kept
	/// (those take a moment each), then the most wanted, then in order of asking.
	/// </summary>
	static async Task<bool> Turn( int mine, bool kept, params string[] assets )
	{
		Waiting me;
		lock ( line ) line.Add( me = new Waiting { Number = ticket++, Assets = assets, Kept = kept, Since = RealTime.Now } );
		while ( true )
		{
			lock ( line )
			{
				if ( mine != generation ) { line.Remove( me ); return false; }
				if ( running < AtOnce && Next() == me ) { line.Remove( me ); running++; return true; }
			}
			await GameTask.DelayRealtime( 30 );
		}
	}

	static Waiting Next()
	{
		Waiting best = null; float most = 0;
		foreach ( var w in line )
		{
			float much = w.Kept ? float.MaxValue : w.Assets.Sum( a => wanted.GetValueOrDefault( a ) );
			if ( much <= 0 && RealTime.Now - w.Since < Patience ) continue;
			if ( best is null || much > most || (much == most && w.Number < best.Number) ) { best = w; most = much; }
		}
		return best;
	}

	static void Leave( int mine ) { lock ( line ) if ( mine == generation ) running = Math.Max( 0, running - 1 ); }

	/// <summary>The lifter keeps its inputs in static state, so one lift runs at a time.</summary>
	static readonly object gate = new();

	/// <summary>The lift already under way or done for this shader, or null - never starts or retries one.</summary>
	public static Task<Lifted> Peek( string shaderAsset ) { lock ( cache ) return cache.TryGetValue( shaderAsset, out var t ) ? t : null; }

	/// <summary>The lifted, compiled shader for a Frostbite shader asset (its EBX path, any case), or null on failure.</summary>
	public static Task<Lifted> Get( string shaderAsset )
	{
		lock ( cache )
		{
			// a failed lift or compile is kept, so a broken shader is not retried by every model that uses it;
			// mec_lift_clear starts over (after a fix to the lifter, say)
			if ( !cache.TryGetValue( shaderAsset, out var task ) || task.IsFaulted || (task.IsCompletedSuccessfully && task.Result.Cancelled) )
			{
				cache[shaderAsset] = task = Build( shaderAsset );
				Requested++;
				int mine = generation;
				_ = task.ContinueWith( _ => { if ( mine == generation ) System.Threading.Interlocked.Increment( ref Finished ); } );   // failures count as finished too
			}
			return task;
		}
	}


	/// <summary>
	/// Gets shaders ready that will soon be wanted, as far as an earlier session has kept their compiles: that takes a moment. Nothing is compiled for it, and
	/// nothing is said about it.
	/// </summary>
	public static void Warm( IEnumerable<string> assets ) { foreach ( var a in assets ) lock ( cache ) if ( !cache.ContainsKey( a ) ) cache[a] = Build( a, true ); }

	/// <summary>
	/// Forget every lifted shader and the lifter's inputs. Static state outlives a code hotload, so after changing the
	/// lifter this is what makes the next request lift again rather than hand back the old result.
	/// </summary>
	public static void Clear()
	{
		library = null;
		lock ( cache ) cache.Clear();
		lock ( sameText ) sameText.Clear();
		lock ( packs ) packs.Clear();
		lock ( line ) { generation++; running = 0; line.Clear(); }
		Requested = Finished = 0;
		lock ( gate ) { inputs = null; mount = null; harvest = null; }
	}

	/// <summary>Whether a surface on this shader is see-through, from the shader database - no compile.</summary>
	public static bool IsSeeThrough( string shaderAsset )
	{
		lock ( gate ) { Prepare(); return inputs.IsSeeThrough( shaderAsset ); }
	}

	/// <summary>
	/// Whether this shader has a second pass ("emissive", "edge") or none, from the lift lists alone - no compile. A model
	/// built before the shader is ready needs a mesh for that pass up front (see LiftedMaterials).
	/// </summary>
	public static string PassKindOf( string shaderAsset )
	{
		lock ( gate )
		{
			Prepare();
			return inputs.PassKindOf( shaderAsset );
		}
	}
	/// <summary>Which of a mesh's UV sets a surface on this shader reads into TEXCOORD0 and TEXCOORD1, from the game's input layout - no compile.</summary>
	public static (int Slot0, int Slot1) UvSetsOf( string shaderAsset )
	{
		lock ( gate )
		{
			Prepare();
			return inputs.UvSetsOf( shaderAsset );
		}
	}
	static void Prepare()
	{
		var current = GameMount.Mounted as GameMount;
		if ( current?.Frostbite is null ) throw new InvalidOperationException( "the Catalyst mount is not mounted" );
		if ( inputs is not null && ReferenceEquals( current, mount ) ) return;

		// Every shader the game has, so any material can be lifted; the lists cost a quarter of a second.
		mount = current;
		if ( Stale( library ) ) library = null;
		var lib = library ??= CatalystLiftInputs.LoadLibrary( mount.Frostbite );
		var shaders = mount.Frostbite.Ebx.Keys.Where( n => lib.TryGet( n, out _ ) ).ToList();
		inputs = new CatalystLiftInputs( mount.Frostbite, lib, shaders, mount.Materials, line => Log.Info( "Catalyst: ShaderLift: " + line ) );
		// the mount's own include files, shared with its fog pass
		inputs.IncludeResolver = name => (FileSystem.Mounted.FileExists( "shaders/" + name ) ? FileSystem.Mounted.ReadAllText( "shaders/" + name ) : ShaderIncludes.Of( name ))?.Replace( "\r\n", "\n" ).TrimEnd( '\n' ).Split( '\n' );   // no line end at the end, as in the copies: or the editor and the packaged mount compile each other's shaders again
		LiftContext.Inputs = inputs;
		LiftContext.All = true;
		LiftContext.CatalystFog = true;   // shaders that blend fog themselves, with Catalyst's fog
		LiftContext.EngineFeatures = true;   // and blend or cut out under F_TRANSLUCENT / F_ALPHA_TEST, which is where Borealis looks
		LiftContext.Lightmap = true;   // lit by the light map from the game's Enlighten data, where an object has one
		LiftContext.RuntimeArrays = true;   // the mount builds each texture array itself (TextureArrays)
		LiftContext.GlowAsDrawn = true;   // glow through the surface's own colour where the game's lighting does that
		LiftContext.Reset();
		harvest = new Harvest();
		packOf = new( StringComparer.OrdinalIgnoreCase ); table = mount.ShaderPackTable;
		for ( int k = 0; k < table.Count; k++ ) foreach ( var unit in table[k] ) packOf[unit] = k;
	}

	/// <summary>A shader's text, and that of its second pass if it has one, with what each declares put into the result. Hold the gate.</summary>
	static (string Main, string Pass) Lift( string shaderAsset, Lifted result )
	{
		string mainText = null, passText = null;
		Prepare();
		string leaf = inputs.LeafOf( shaderAsset );
		if ( inputs.Focus( shaderAsset ) ) LiftContext.ResetLists();   // a leaf two shaders share now names this one
		if ( leaf is null ) { result.Error = "not in the shader database"; return default; }
		result.Leaf = leaf;
		foreach ( var source in LiftContext.LoadSources( "^" + Regex.Escape( leaf ) + "$" ) )
		{
			var r = Lifter.Lift( source, harvest );
			if ( r is null ) continue;
			string text = Lean( LiftContext.Flatten( r.Text ), r.Translucent );
			if ( source.Companion is null ) { mainText = text; result.RelPath = r.RelPath; result.Family = r.Family.ToString(); result.Flags.AddRange( r.Flags ); result.Textures = r.Textures; result.Params = r.Params; result.Translucent = r.Translucent; result.AlphaTest = r.AlphaTest; }
			else { passText = text; result.PassKind = source.Companion; result.PassTextures = r.Textures; result.PassParams = r.Params; result.PassTranslucent = r.Translucent; result.PassAlphaTest = r.AlphaTest; }
		}
		if ( mainText is not null ) result.EngineFlags = FlagsIn( mainText );
		if ( passText is not null ) result.PassEngineFlags = FlagsIn( passText );
		return (mainText, passText);
	}

	// ---------------------------------------------------------------- packs

	/// <summary>A pack that has been compiled, and the place of each shader in it. A shader that is not in there after all compiles by itself.</summary>
	sealed class Made { public Shader Shader; public readonly Dictionary<string, PackPlace> Places = new( StringComparer.OrdinalIgnoreCase ); public bool Cancelled, NotKept; }

	static readonly Dictionary<int, Task<Made>> packs = new();
	static IReadOnlyList<string[]> table = Array.Empty<string[]>();
	static Dictionary<string, int> packOf = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>How the table writes a shader's second pass: its asset and this.</summary>
	const string SecondPass = "+";

	/// <summary>The pack one drawing of a shader is in, made if it has not been; null for a shader that is in none.</summary>
	static async Task<Made> PackWith( string unit, int mine, bool onlyKept )
	{
		if ( !Packs || !packOf.TryGetValue( unit, out int pack ) ) return null;
		while ( true )
		{
			Task<Made> task;
			lock ( packs ) if ( !packs.TryGetValue( pack, out task ) || task.IsFaulted || (task.IsCompletedSuccessfully && task.Result.Cancelled) ) packs[pack] = task = MakePack( pack, onlyKept );
			var made = await task;
			if ( !made.NotKept || onlyKept || mine != generation ) return made;   // else it had only been looked for among the kept ones, and now somebody wears it
		}
	}

	static async Task<Made> MakePack( int number, bool onlyKept )
	{
		var made = new Made(); int mine = generation; var units = table[number]; var parts = new List<PackPart>(); var whose = new List<string>(); ShaderPack pack = null;
		try
		{
			await GameTask.WorkerThread();
			foreach ( var unit in units )
			{
				bool second = unit.EndsWith( SecondPass ); (string Main, string Pass) text;
				lock ( gate ) text = Lift( second ? unit[..^SecondPass.Length] : unit, new Lifted() );
				await GameTask.DelayRealtime( 1 ); await GameTask.WorkerThread();   // model loaders ask the lifter small things in between, some of them on the main thread: one shader is no wait, 32 are
				if ( mine != generation ) { made.Cancelled = true; return made; }
				if ( (second ? text.Pass : text.Main) is not { } own ) continue;
				var part = PackPart.Read( unit[(unit.LastIndexOf( '/' ) + 1)..], own, out _ );
				if ( part is null || (parts.Count > 0 && part.Frame != parts[0].Frame) ) continue;   // the table is a promise of the lifter's as it was: whoever no longer fits goes by itself
				parts.Add( part ); whose.Add( unit );
			}
			if ( parts.Count > 1 ) { pack = ShaderPack.Make( parts ); pack.Text = SceneValues.Read( pack.Text ); }
		}
		catch ( Exception ex ) { Log.Warning( $"Catalyst: shader pack {number}: {ex.Message}; its shaders are compiled one by one" ); pack = null; }
		finally { await GameTask.MainThread(); }
		if ( pack is null ) return made;

		bool kept = IsKept is { } isKept && isKept( pack.Text );
		if ( onlyKept && !kept ) { made.Cancelled = made.NotKept = true; return made; }
		var assets = whose.Select( u => u.EndsWith( SecondPass ) ? u[..^SecondPass.Length] : u ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
		if ( !await Turn( mine, kept, assets ) ) { made.Cancelled = true; return made; }
		var started = RealTime.Now; string most; lock ( FrostbiteShaders.line ) most = assets.MaxBy( a => wanted.GetValueOrDefault( a ) );
		var line = Note( $"{most[(most.LastIndexOf( '/' ) + 1)..]} and {parts.Count - 1} more", "Compiling" ); var result = new Lifted();
		try { made.Shader = await Compile( $"mec/packs/pack_{number:00}", pack.Text, result ); }
		finally { Leave( mine ); }
		if ( RealTime.Now - started < 0.5 && made.Shader is not null ) lock ( activity ) activity.Remove( line );
		else Note( null, made.Shader is null ? (result.Cancelled ? "Cancelled" : "Failed") : "Done", line );
		made.Cancelled = made.Shader is null && result.Cancelled;
		if ( made.Shader is not null ) for ( int k = 0; k < whose.Count; k++ ) made.Places[whose[k]] = pack.Places[k];
		return made;
	}

	static async Task<Lifted> Build( string shaderAsset, bool onlyKept = false )
	{
		var result = new Lifted(); int mine = generation;
		string mainText = null, passText = null;
		try
		{
			await GameTask.WorkerThread();
			lock ( gate ) (mainText, passText) = Lift( shaderAsset, result );
			if ( result.Leaf is null ) return result;
		}
		catch ( Exception ex ) { result.Error = "lift failed: " + ex.Message; result.Cancelled = onlyKept; return result; }
		finally { await GameTask.MainThread(); }

		if ( mainText is null ) { result.Error ??= "nothing lifted"; return result; }
		double started = RealTime.Now;
		if ( await PackWith( shaderAsset, mine, onlyKept ) is { } pack )
		{
			if ( pack.Cancelled ) { result.Cancelled = true; result.Error = pack.NotKept ? "not asked for yet" : "the mount started over"; return result; }
			if ( pack.Places.TryGetValue( shaderAsset, out var place ) ) (result.Shader, result.Place, mainText) = (pack.Shader, place, null);
		}
		if ( passText is not null && await PackWith( shaderAsset + SecondPass, mine, onlyKept ) is { } other )
		{
			if ( other.Cancelled ) { result.Cancelled = true; result.Error = other.NotKept ? "not asked for yet" : "the mount started over"; return result; }
			if ( other.Places.TryGetValue( shaderAsset + SecondPass, out var place ) ) (result.Pass, result.PassPlace, passText) = (other.Shader, place, null);
		}
		if ( mainText is null && passText is null ) { Report( RealTime.Now - started ); return result; }

		// what no pack has, by itself
		if ( mainText is not null ) mainText = SceneValues.Read( mainText );
		if ( passText is not null ) passText = SceneValues.Read( passText );
		bool kept = IsKept is { } isKept && (mainText is null || isKept( mainText )) && (passText is null || isKept( passText ));
		if ( onlyKept && !kept ) { result.Cancelled = true; result.Error = "not asked for yet"; return result; }
		if ( !await Turn( mine, kept, shaderAsset ) ) { result.Cancelled = true; result.Error = "the mount started over"; return result; }
		string name = "mec/" + result.RelPath.ToLowerInvariant().Replace( ".shader", "" );
		started = RealTime.Now;
		var line = Note( result.Leaf, "Compiling" );
		try
		{
			if ( mainText is not null ) result.Shader = await Compile( name, mainText, result );
			if ( passText is not null ) result.Pass = await Compile( name + "_pass", passText, result );
		}
		finally { Leave( mine ); }
		double took = RealTime.Now - started;
		// a shader already in s&box's disk cache comes back at once: no line for it, it was never really compiling
		if ( took < 0.5 && result.Shader is not null ) lock ( activity ) activity.Remove( line );
		else Note( result.Leaf, result.Shader is null ? (result.Cancelled ? "Cancelled" : "Failed") : "Done", line );
		Report( took );
		return result;
	}



	/// <summary>
	/// Called with a shader's name and text just before it is compiled. In the editor this puts the compile an earlier session
	/// made where s&amp;box looks for it (Editor/ShaderKeeper.cs), and the compile that follows finds nothing left to do.
	/// </summary>
	public static Func<string, string, Task> Restore;
	/// <summary>Whether such a compile is there for a shader's text: those go first.</summary>
	public static Func<string, bool> IsKept;

	/// <summary>The folder a shader's compile is kept in, from its text.</summary>
	public static string KeptAs( string text )
	{
		// FNV-1a, twice over for 128 bits; a line end is a line end
		ulong a = 14695981039346656037, b = 1099511628211 * 31 + 7;
		foreach ( char c in text ) { if ( c == '\r' ) continue; a = (a ^ c) * 1099511628211; b = (b ^ c) * 1099511628211 + 0x9E3779B97F4A7C15; }
		return $"{a:x16}{b:x16}";
	}

	/// <summary>A line in the console while shaders build: only what no earlier editor session has kept.</summary>
	static void Report( double seconds )
	{
		bool fresh = seconds > 0.5;
		if ( fresh && (RealTime.Now - lastReport > 5 || Finished == Requested) )
		{
			lastReport = RealTime.Now;
			Log.Info( $"Catalyst: building Catalyst's shaders: {Finished} of {Requested} ready" );
		}
	}

	/// <summary>The engine flags a shader's own text turns on: BoolAttribute( name, true ), commented lines aside.</summary>
	static string[] FlagsIn( string text ) => Regex.Matches( text, @"(?m)^[ \t]*BoolAttribute\(\s*(\w+)\s*,\s*true\s*\)" ).Select( m => m.Groups[1].Value ).Distinct().ToArray();

	/// <summary>One line of the compile history the indicator lists: a shader, and whether it is compiling, done or failed.</summary>
	public sealed class Activity { public string Leaf; public string State; public double At; }
	static readonly List<Activity> activity = new();

	/// <summary>The history, newest last: what is compiling now and what finished recently (RealTime.Now in At).</summary>
	public static Activity[] RecentActivity( double keepSeconds )
	{
		lock ( activity )
		{
			double now = RealTime.Now;
			activity.RemoveAll( a => a.State != "Compiling" && now - a.At > keepSeconds );
			return activity.ToArray();
		}
	}

	/// <summary>What s&amp;box is compiling, or reading back from its cache: it does one at a time, in the order asked. Null when nothing is.</summary>
	public static Activity Current { get { lock ( activity ) return activity.Where( a => a.State == "Compiling" ).MinBy( a => a.At ); } }

	static Activity Note( string leaf, string state, Activity line = null )
	{
		lock ( activity )
		{
			line ??= new Activity { Leaf = leaf };
			if ( !activity.Contains( line ) ) activity.Add( line );
			line.State = state; line.At = RealTime.Now;
			return line;
		}
	}
	/// <summary>Compile one lifted shader; a compiler error becomes the result's Error rather than an exception.</summary>
	static ShaderLibrary library;

	/// <summary>A library read before the reader kept the vertex input layouts (a hotload keeps the old one): read it again at the next mount.</summary>
	static bool Stale( ShaderLibrary lib ) =>
		lib is not null && !lib.Shaders.Values.SelectMany( l => l ).Any( x => x.Solution.Vertex?.VertexRecords is not null );

	/// <summary>The game's shaders, read once for everybody who translates some.</summary>
	internal static async Task<ShaderLibrary> Library( GameMount mount )
	{
		if ( library is { } known && !Stale( known ) ) return known;
		var read = await Background.Run( () => CatalystLiftInputs.LoadLibrary( mount.Frostbite ) );
		return library = read;
	}

	/// <summary>Compile a shader that is not a surface's, in its turn among the others. Null when that fails.</summary>
	internal static async Task<Shader> Own( string name, string text )
	{
		int mine = generation;
		if ( !await Turn( mine, IsKept is { } kept && kept( text ), name ) ) return null;
		try { return await Compile( name, text, new Lifted() ); }
		finally { Leave( mine ); }
	}

	/// <summary>
	/// Leaves out of a shader the variants that are never drawn here, before it is compiled. The engine compiles every one a shader could be drawn with,
	/// and nearly all of a compile is s&amp;box's own lighting in each of them, so this is what takes the time; on a weak laptop a minute or two a
	/// shader (user report 2026-12-17). Never drawn: with a light map of s&amp;box's (the light maps here are the mount's own, FrostbiteEnlighten); a
	/// see-through surface as a solid one; and a see-through surface's depth, which Borealis leaves out for translucent draws (see LiftedMaterials).
	/// Measured with the engine's own compiler: a third less work for a solid surface, nearly two thirds less for glass.
	/// </summary>
	internal static string Lean( string text, bool translucent )
	{
		const string vertex = "#include \"sbox/vertex.slangh\"", pixel = "#include \"sbox/pixel.slangh\"";
		int at = text.IndexOf( vertex, StringComparison.Ordinal ); if ( at >= 0 ) text = text.Insert( at + vertex.Length, "\n\tDynamicComboRule( Requires1( D_BAKED_LIGHTING_FROM_LIGHTMAP, 0 ) );" );
		if ( !translucent || !text.Contains( "Feature( F_TRANSLUCENT", StringComparison.Ordinal ) ) return text;
		at = text.IndexOf( pixel, StringComparison.Ordinal ); if ( at >= 0 ) text = text.Insert( at + pixel.Length, "\n\tStaticComboRule( Requires1( S_TRANSLUCENT == 0, S_TRANSLUCENT ) );" );
		return Regex.Replace( text, @"(?m)^Mode\( Depth \);\r?\n", "" );
	}

	/// <summary>One compile for shaders that differ in their names and comments alone: 52 of the 579 there are.</summary>
	static readonly Dictionary<string, Task<Shader>> sameText = new();
	static string Plain( string text ) => Regex.Replace( Regex.Replace( text, @"//[^\n]*", "" ), @"\s+", " " );

	static Task<Shader> Compile( string name, string text, Lifted result )
	{
		string plain = Plain( text ); Task<Shader> one;
		lock ( sameText ) { if ( !sameText.TryGetValue( plain, out one ) || one.IsCanceled || one.IsFaulted || one.IsCompletedSuccessfully && one.Result is null ) sameText[plain] = one = CompileOnce( name, text, result ); else Log.Info( $"Catalyst: {name} is the same as a shader compiled before" ); }
		return Shared( one, result );
	}
	static async Task<Shader> Shared( Task<Shader> one, Lifted result ) { var shader = await one; if ( shader is null ) result.Error ??= "compile returned nothing"; return shader; }

	static async Task<Shader> CompileOnce( string name, string text, Lifted result )
	{
		try
		{
			if ( Restore is { } restore ) await restore( name, text );
			var shader = await Shader.CompileAsync( name, text );
			if ( shader is null ) result.Error ??= name + ": compile returned nothing";
			return shader;
		}
		catch ( OperationCanceledException )
		{
			result.Cancelled = true;
			result.Error ??= name + ": cancelled";
			return null;
		}
		catch ( Exception ex )
		{
			var first = ex.Message.Split( '\n' ).FirstOrDefault( l => l.Contains( "error" ) ) ?? ex.Message.Split( '\n' )[0];
			result.Error ??= name + ": " + first.Trim();
			Log.Warning( $"Catalyst: {name} did not compile: {ex.Message}" );
			return null;
		}
	}
	public static async void Command( string shaderAsset )
	{
		var started = RealTime.Now;
		var r = await Get( shaderAsset );
		Log.Info( $"Catalyst: {shaderAsset}: {(r.Error ?? "ok")} - {r.Leaf} as {r.Family}, {(r.Pass is null ? "one pass" : "second pass " + r.PassKind)}, " +
			$"{(RealTime.Now - started) * 1000:0} ms{(r.Flags.Count > 0 ? "; " + string.Join( " | ", r.Flags.Distinct() ) : "")}" );
	}
}
