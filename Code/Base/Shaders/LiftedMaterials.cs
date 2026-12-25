using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;
using Frostbite3.ShaderLift;

namespace Frostbite3.Base;

/// <summary>
/// Materials on Catalyst's own shaders, lifted on this machine (FrostbiteShaders). Every input the lifted shader declares
/// is set from the game's material: its textures by parameter name, the shader's baked textures where the material
/// names none, and its vector, bool and array parameters. A section whose shader is still compiling wears the checker
/// (<see cref="Checker"/>) and is switched to the real material when it is ready.
/// </summary>
public static class LiftedMaterials
{
	/// <summary>Draw sections with Catalyst's lifted shaders where they are ready (off: always the placeholder material).</summary>
	public static bool Enabled { get; set; } = true;

	// Found again while something wears them; with the last one its textures go too. (The dictionary is what the lock is on.)
	static readonly Dictionary<string, (WeakReference<Material> Main, WeakReference<Material> Pass)> cache = new();
	static readonly HashSet<string> names = new();
	static readonly List<(WeakReference<Material> Material, Shader Shader, bool Translucent, bool AlphaTest)> made = new();
	static int count;

	internal static int Alive { get { lock ( cache ) return made.Count( m => m.Material.TryGetTarget( out _ ) ); } }

	/// <summary>Whether the engine sees the lifted materials as their shaders mean them: translucent ones in the translucent layer.</summary>
	public static void ReportFlags()
	{
		var made = LiftedMaterials.made.Select( m => (Material: m.Material.TryGetTarget( out var x ) ? x : null, m.Shader, m.Translucent, m.AlphaTest) ).Where( m => m.Material is not null ).ToList();
		int want = made.Count( m => m.Translucent ), has = made.Count( m => m.Translucent && m.Material.Flags.IsTranslucent ), wrong = made.Count( m => !m.Translucent && m.Material.Flags.IsTranslucent );
		Log.Info( $"Catalyst: {made.Count} lifted materials; {want} should be translucent, the engine sees {has} of them so, and {wrong} others wrongly; " +
			$"alpha test {made.Count( m => m.AlphaTest )}, seen {made.Count( m => m.AlphaTest && m.Material.Flags.IsAlphaTest )}" );
		foreach ( var m in made.Where( m => m.Translucent != m.Material.Flags.IsTranslucent ).Take( 8 ) ) Log.Info( $"  {m.Material.Name} on {m.Shader?.ResourcePath}" );
	}

	/// <summary>How many models, textures and materials of the game are in memory.</summary>
	public static void ReportLoaded() => Log.Info( $"Catalyst: {(GameMount.Mounted as GameMount)?.Loaded ?? "not mounted"}" );

	/// <summary>Forget the materials made so far (after mec_lift_clear, say).</summary>
	public static void Clear()
	{
		lock ( cache )
		{
			cache.Clear(); names.Clear(); made.Clear(); dressed.Clear(); Variations.Clear(); round++;
			foreach ( var key in standinByKey.Where( x => !x.Value.TryGetTarget( out _ ) ).Select( x => x.Key ).ToList() ) standinByKey.Remove( key );
		}
	}

	/// <summary>
	/// The material, and the second-pass material if Frostbite draws this one twice, for a resolved section material;
	/// null while its shader is not lifted and compiled yet (it is started here) or when it cannot be.
	/// </summary>
	/// <param name="sub">The one SubMaterialIndex this part of the section has, where the loader split it (m_roof_000, m_roof_001): each part
	/// gets a material of its own, so one can be changed without the others. -1 for a whole section.</param>
	/// <param name="slot">The mesh material this is for, in a mesh that comes in variations: its slots have to stay apart even where they look
	/// the same, since a variation may change one and not the other. -1 otherwise.</param>
	public static (Material Main, Material Pass)? TryGet( GameMount host, SectionMaterial sm, string baseName, bool start = true, int sub = -1, int slot = -1 )
	{
		if ( !Enabled || sm?.ShaderName is null ) return null;
		var task = start ? FrostbiteShaders.Get( sm.ShaderName ) : FrostbiteShaders.Peek( sm.ShaderName );
		if ( task is null ) return null;
		if ( !task.IsCompletedSuccessfully || task.Result.Shader is null ) return null;
		var lifted = task.Result;

		var key = Key( sm ) + "|" + sub + "|" + slot;
		lock ( cache )
		{
			if ( cache.TryGetValue( key, out var known ) && known.Main.TryGetTarget( out var oldMain ) )
			{
				if ( known.Pass is null ) return (oldMain, null);
				if ( known.Pass.TryGetTarget( out var oldPass ) ) return (oldMain, oldPass);
			}
			string name = baseName ?? sm.MaterialName ?? lifted.Leaf;
			if ( !names.Add( name ) ) name = $"{name}_{count++}";
			var main = Bind( host, sm, lifted.Main, name );
			var pass = lifted.Second is { } second ? Bind( host, sm, second, name + "_pass" ) : null;
			cache[key] = (new( main ), pass is null ? null : new( pass ));
			if ( made.Count > 2000 && made.Count > 3 * Alive ) made.RemoveAll( m => !m.Material.TryGetTarget( out _ ) );
			return (main, pass);
		}
	}


	// ---------------------------------------------------------------- the checker, until the real thing

	sealed class Pending { public SectionMaterial Sm; public string Name; public bool IsPass; public int Sub, Slot; public bool Dressed; public WeakReference<Material> Real; public int Round; public string ResourceName; }
	static int round;   // goes up whenever all materials are made anew

	/// <summary>The real material a checker slot waits for; null while its shader is not ready, and for a second pass the shader turned out not to have.</summary>
	static Material RealOf( GameMount host, Pending p, out bool ready )
	{
		if ( p.Round == round && p.Real is not null && p.Real.TryGetTarget( out var known ) ) { ready = true; return known; }
		// a material with a resource name of its own (Named): a copy of the real one under that name, so a scene saves the name and loads it again
		if ( p.ResourceName is not null ) { var own = NamedBind( host, p.Sm, p.ResourceName ); ready = own is not null; if ( !ready ) return null; (p.Real, p.Round) = (new( own ), round); return own; }
		if ( p.Slot < 0 && p.Dressed ) { var worn = Ready( host, p.Sm, p.Name, p.IsPass, p.Sub ); ready = worn is not null; if ( ready ) (p.Real, p.Round) = (new( worn ), round); return worn; }
		var real = TryGet( host, p.Sm, p.Name, sub: p.Sub, slot: p.Slot ); ready = real is not null; var material = real is { } r ? p.IsPass ? r.Pass : r.Main : null;
		if ( material is not null ) (p.Real, p.Round) = (new( material ), round); return material;
	}

	/// <summary>
	/// The real materials at once on something that has just come into the world, as far as their shaders are ready. A model keeps the checkers it was built with, and
	/// the round that replaces them comes by only every few seconds: until then each new enemy stood there unfinished, long after everything was there (user
	/// report 2026-12-17). True if nothing on it waits any more.
	/// </summary>
	public static bool Settle( GameMount host, ModelRenderer r )
	{
		if ( !Enabled || host?.Frostbite is null || !r.IsValid() || r.Model is not { } model || standinByKey.Count == 0 ) return true;
		bool all = true; var mats = model.Materials;
		for ( int i = 0; i < mats.Length; i++ )
		{
			// what it wears there: a variation's, or else the model's own
			var now = r.Materials.HasOverride( i ) ? r.Materials.GetOverride( i ) : mats[i]; if ( now is null || !standins.TryGetValue( now, out var p ) ) continue;
			var material = RealOf( host, p, out bool ready ); if ( !ready ) { all = false; continue; } if ( material is null || material == now ) continue;
			r.Materials.SetOverride( i, material );
			if ( p.Dressed ) { int at = i; lock ( cache ) waiting.RemoveAll( w => w.Index == at && w.Renderer.TryGetTarget( out var of ) && of == r ); }
		}
		return all;
	}

	/// <summary>Checker materials built into models before their shader was ready, and which game material each slot is.</summary>
	// weak: these outlive every scene and mount, and a checker is only of interest while some model still has it. Held
	// strongly, 1,839 of them kept the textures of every earlier mount in memory (2026-12-15).
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Material, Pending> standins = new();
	static readonly Dictionary<string, WeakReference<Material>> standinByKey = new();

	/// <summary>
	/// The checker for a section whose shader is still being lifted, a second pass and glass alike (user's call, 2026-12-19: no
	/// stand-ins that imitate the game material or draw nothing; before, glass and second passes drew nothing, and split building
	/// parts drew black). <see cref="Sweep"/> puts the real materials in place on every renderer when the shader is ready, so a
	/// player walks in at once and watches the city turn into Catalyst shader by shader. A copy of the one fallback per section,
	/// all alike: s&amp;box merges the meshes of a model that share a material into one slot (tested 2026-12-19: three meshes, two
	/// materials, two slots), so one shared material would switch every waiting section of a model to the first one's.
	/// </summary>
	public static Material Checker( GameMount host, SectionMaterial sm, string baseName, bool isPass, int sub = -1, int slot = -1, bool dressed = false )
	{
		var key = (dressed ? "D" : "") + (isPass ? "P|" : "M|") + Key( sm ) + "|" + sub + "|" + slot;
		lock ( cache )
		{
			if ( standinByKey.TryGetValue( key, out var old ) && old.TryGetTarget( out var made ) ) return made;
			var m = host.Fallback.CreateCopy( $"{baseName}{(isPass ? "_pass" : "")}_pending_{standinByKey.Count}" );
			standins.AddOrUpdate( m, new Pending { Sm = sm, Name = baseName, IsPass = isPass, Sub = sub, Slot = slot, Dressed = dressed } );
			standinByKey[key] = new( m );
			_ = FrostbiteShaders.Get( sm.ShaderName );   // start it now, nearest models first since they are built first
			return m;
		}
	}

	// ---------------------------------------------------------------- materials with resource names (for mod makers, 2026-12-22)

	/// <summary>The real material bound anew under a resource name (its own textures held, its features set as Bind sets them); null while its shader is not ready.</summary>
	static Material NamedBind( GameMount host, SectionMaterial sm, string resourceName )
	{
		if ( !Enabled || sm?.ShaderName is null || FrostbiteShaders.Get( sm.ShaderName ) is not { IsCompletedSuccessfully: true } task || task.Result.Shader is null ) return null;
		return Bind( host, sm, task.Result.Main, resourceName );
	}

	/// <summary>
	/// The new values of a named material in place (a Frostbite Material edited in the editor): true if done, false if its shader is not the one
	/// that material was made with (then a new one has to be made) or is not ready.
	/// </summary>
	public static bool Refill( GameMount host, Material material, SectionMaterial sm )
	{
		if ( material is null || sm?.ShaderName is null || FrostbiteShaders.Get( sm.ShaderName ) is not { IsCompletedSuccessfully: true } task || task.Result.Shader is not { } shader ) return false;
		if ( standins.TryGetValue( material, out _ ) || !made.Any( m => m.Shader == shader && m.Material.TryGetTarget( out var x ) && x == material ) ) return false;
		if ( (packed.TryGetValue( material, out var slots ) ? slots.Place : null) != task.Result.Place ) return false;   // another shader of the same pack
		Fill( material, host, sm, task.Result.Main, material.Name ); return true;
	}

	/// <summary>Named checkers made this session: the sweep also looks at what renderers wear as overrides while there are any.</summary>
	static int namedCheckers;

	/// <summary>
	/// A game material as a material of its own under a resource name (a mount path, mount://&lt;ident&gt;/...vmat): a scene that wears it saves that
	/// name and loads it again through the mount. Its shader ready, a copy of the real material under the name; else a checker under the name,
	/// which the sweep swaps for that copy on every renderer wearing it (<see cref="Settle"/>). Each call makes a new one: a mount loader keeps
	/// its own (the engine registers it under the loader's path).
	/// </summary>
	public static Material Named( GameMount host, SectionMaterial sm, string resourceName, string baseName )
	{
		if ( NamedBind( host, sm, resourceName ) is { } own ) return own;
		lock ( cache )
		{
			var m = host.Fallback.CreateCopy( resourceName ); namedCheckers++;
			standins.AddOrUpdate( m, new Pending { Sm = sm, Name = baseName, ResourceName = resourceName } );
			standinByKey["N|" + resourceName + "|" + standinByKey.Count] = new( m );
			_ = FrostbiteShaders.Get( sm.ShaderName );
			return m;
		}
	}

	/// <summary>Puts a material in place of every renderer slot that wears one under the same name (a Frostbite Material edited in the editor).</summary>
	public static int Replace( Scene scene, string resourceName, Func<Material> make )
	{
		if ( scene is null || string.IsNullOrEmpty( resourceName ) ) return 0; int done = 0; Material made = null;
		foreach ( var r in scene.GetAllComponents<ModelRenderer>() )
		{
			if ( r.Model is not { } model ) continue; var mats = model.Materials;
			for ( int i = 0; i < mats.Length; i++ )
			{
				var now = r.Materials.HasOverride( i ) ? r.Materials.GetOverride( i ) : mats[i];
				if ( now is null || !string.Equals( now.Name, resourceName, StringComparison.OrdinalIgnoreCase ) ) continue;
				made ??= make(); if ( made is null ) return done; r.Materials.SetOverride( i, made ); done++;
			}
		}
		return done;
	}

	/// <summary>A texture named by a path of the project (or any resource path) rather than a game texture asset: it has an extension.</summary>
	internal static bool IsFilePath( string asset ) => asset is not null && (asset.Contains( "://" ) || System.IO.Path.HasExtension( asset ));

	// ---------------------------------------------------------------- object variations

	// what a varied slot gets once its shader is ready, and the renderers still waiting for that
	static readonly Dictionary<(SectionMaterial Sm, bool Pass, int Sub), WeakReference<Material>> dressed = new();
	static readonly List<(WeakReference<ModelRenderer> Renderer, int Index, Pending P)> waiting = new();
	static Material nothing;

	/// <summary>Put a variation's material in one slot of a renderer: now if its shader is ready, else the checker until it is.</summary>
	public static void Dress( GameMount host, ModelRenderer renderer, int index, SectionMaterial sm, string name, bool isPass, int sub )
	{
		if ( !Enabled ) { if ( !isPass ) renderer.Materials.SetOverride( index, host.Fallback ); return; }
		if ( Ready( host, sm, name, isPass, sub ) is { } material ) { renderer.Materials.SetOverride( index, material ); return; }
		renderer.Materials.SetOverride( index, Checker( host, sm, name, isPass, sub, dressed: true ) );
		lock ( cache ) waiting.Add( (new( renderer ), index, new Pending { Sm = sm, Name = name, IsPass = isPass, Sub = sub, Slot = -1 }) );
	}

	static Material Ready( GameMount host, SectionMaterial sm, string name, bool isPass, int sub )
	{
		lock ( cache ) if ( dressed.TryGetValue( (sm, isPass, sub), out var worn ) && worn.TryGetTarget( out var known ) ) return known;
		if ( TryGet( host, sm, name, sub: sub ) is not { } real ) return null;
		// a variation whose shader has no second pass, on a mesh that has one
		var material = !isPass ? real.Main : real.Pass ?? (nothing ??= Material.Create( "catalyst_nothing", "shaders/mec/nodraw.shader" ));
		lock ( cache ) dressed[(sm, isPass, sub)] = new( material );
		return material;
	}

	static string Key( SectionMaterial sm )
	{
		static string Join( IEnumerable<float> v ) => string.Join( ",", v );
		return sm.ShaderName + "|" + string.Join( ";", sm.AllTextures.Select( t => t.Parameter + "=" + t.Texture ) )
			+ "|" + string.Join( ";", sm.Vectors.Select( v => v.Key + "=" + Join( v.Value ) ) )
			+ "|" + string.Join( ";", sm.Bools.Select( b => b.Key + "=" + b.Value ) )
			+ "|" + string.Join( ";", sm.Arrays.Select( a => a.Key + "=" + string.Join( "/", a.Value.Select( Join ) ) ) );
	}


	sealed class Look
	{
		public int Seen = -1; public double At = double.NegativeInfinity;   // the finished count at the last round's start and when that was (RealTime.Now; a stored RealTimeSince has 16 s steps)
		public double Props = double.NegativeInfinity; public int Many = int.MaxValue;   // when what players have spawned was last looked through, and how many renderers there are in all
		public double Frame = double.NaN;                                            // the frame this last ran in
		public FrostbiteShaderCompileIndicator Indicator;                            // checked rather than made once: one made while the city was still loading did not survive it
		public Round Round;                                                          // the one under way
		public List<Job> Jobs = new();                                               // the materials to be made, nearest first
	}

	/// <summary>One look at every renderer of a scene, some of them each frame.</summary>
	sealed class Round
	{
		public ModelRenderer[] All; public (WeakReference<ModelRenderer> Renderer, int Index, Pending P)[] Varied; public int At; public Vector3 Eye;
		public bool Fresh;   // begun for a shader that has just come, not only because it was time again
		public readonly Dictionary<Model, List<(int Index, Pending P)>> SlotsOf = new();
		// what is still missing, by how much of the view it takes up: the order shaders compile in (FrostbiteShaders.Turn)
		public readonly Dictionary<string, float> Missing = new( StringComparer.OrdinalIgnoreCase );
		public readonly Dictionary<object, Job> Jobs = new();
		public readonly HashSet<(WeakReference<ModelRenderer>, int, Pending)> Done = new();
	}

	/// <summary>One material whose shader is ready: its textures are read on another thread, then it is made and put on everything that waits for it.</summary>
	sealed class Job
	{
		public object Key; public SectionMaterial Sm; public Func<GameMount, Material> Make; public float Near = float.MaxValue; public TextureReads Reads;
		public readonly List<(ModelRenderer Renderer, int Index)> On = new();
	}
	/// <summary>How many materials' textures are read at a time (ours).</summary>
	const int ReadTogether = 4;
	/// <summary>The part of a frame this may take, and the least and most in seconds (ours): little while somebody plays, more in the long frames of a city that is still loading.</summary>
	const double FrameShare = 0.2, LeastTime = 0.003, MostTime = 0.1;

	// Alive as long as the scene. As a dictionary this kept the last city anybody left, with everything in it, in memory
	// until another scene asked for materials (s&box said so: "still referenced 30 s after it was destroyed", 2026-12-16).
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Scene, Look> looks = new();

	/// <summary>
	/// Goes round a scene after each finished shader, and every few seconds anyway (checkers placed after the last one
	/// finished). Called every frame by the city's CatalystLevel and by LiftedMaterialSystem; it rations itself.
	/// </summary>
	public static void Tick( Scene scene )
	{
		if ( !Enabled || scene is null ) return;
		var look = looks.GetValue( scene, _ => new() );
		// first visit: Catalyst's activity icon while shaders compile
		if ( FrostbiteShaders.Finished < FrostbiteShaders.Requested && !look.Indicator.IsValid() )
			look.Indicator = FrostbiteShaderCompileIndicator.Ensure( scene );
		if ( standinByKey.Count == 0 ) return;
		if ( GameMount.Mounted is not GameMount { Frostbite: not null } host ) { look.Round = null; look.Jobs.Clear(); return; }
		double now = RealTime.Now; if ( now == look.Frame ) return; look.Frame = now;
		// what somebody has just spawned need not wait for the round through the whole city
		if ( now - look.Props >= 0.2 ) { look.Props = now; Spawned( look, scene ); }
		if ( look.Round is null && now - look.At >= 0.5 && (FrostbiteShaders.Finished != look.Seen || now - look.At >= (look.Many < 3000 ? 0.5 : 4)) )
		{
			look.Round = Begin( scene, look.Seen != FrostbiteShaders.Finished ); look.Many = look.Round.All.Length;
			look.Seen = FrostbiteShaders.Finished; look.At = now;
		}
		Sweep( look, host, Math.Clamp( RealTime.Delta * FrameShare, LeastTime, MostTime ) );
	}

	/// <summary>Whether shaders are ready that are not on everything yet: for whoever wants a picture of the finished scene.</summary>
	public static bool Dressing( Scene scene ) => Enabled && scene is not null && standinByKey.Count > 0 && looks.TryGetValue( scene, out var look )
		&& (look.Jobs.Count > 0 || look.Round is { Fresh: true } || look.Seen != FrostbiteShaders.Finished);

	/// <summary>
	/// Puts the real materials where checkers wait and their shader is ready: a round through every renderer finds them, then each material is made,
	/// nearest first, once its textures have been read (<see cref="TextureReads"/>). All of it as far as this frame's time goes: a pack brings up to 32 shaders
	/// at once, and hundreds of materials with them.
	/// </summary>
	static void Sweep( Look look, GameMount host, double seconds )
	{
		long from = System.Diagnostics.Stopwatch.GetTimestamp(); bool Over( double share ) => System.Diagnostics.Stopwatch.GetElapsedTime( from ).TotalSeconds > seconds * share;
		int reading = 0;
		for ( int i = 0; i < look.Jobs.Count && reading < ReadTogether; i++ )
		{
			var job = look.Jobs[i];
			job.Reads ??= ReadAhead( look, host, job.Sm );
			if ( !job.Reads.Done ) { reading++; continue; }
			if ( Over( look.Round is null ? 1 : 0.7 ) ) break;
			look.Jobs.RemoveAt( i-- );
			if ( job.Reads.With( () => job.Make( host ) ) is not { } material ) continue;
			foreach ( var (renderer, index) in job.On ) if ( renderer.IsValid() && Waits( renderer, index ) ) renderer.Materials.SetOverride( index, material );
		}

		if ( look.Round is not { } round ) return;
		int all = round.All.Length + round.Varied.Length;
		do { for ( int k = 0; k < 32 && round.At < all; k++, round.At++ ) if ( round.At < round.All.Length ) Visit( round.All[round.At], round ); else VisitVaried( round.Varied[round.At - round.All.Length], round ); }
		while ( round.At < all && !Over( 1 ) );
		if ( round.At < all ) return;

		// seen everything: what is being read already stays so, the rest in the order of now
		look.Round = null;
		foreach ( var old in look.Jobs ) if ( old.Reads is not null && round.Jobs.TryGetValue( old.Key, out var same ) ) same.Reads = old.Reads;
		look.Jobs = round.Jobs.Values.OrderBy( j => j.Near ).ToList();
		if ( round.Done.Count > 0 ) lock ( cache ) waiting.RemoveAll( round.Done.Contains );
		FrostbiteShaders.SetWanted( round.Missing );
	}

	static Round Begin( Scene scene, bool fresh )
	{
		var round = new Round { All = scene.GetAllComponents<ModelRenderer>().ToArray(), Eye = scene.Camera?.WorldPosition ?? Vector3.Zero, Fresh = fresh };
		lock ( cache ) round.Varied = waiting.ToArray(); return round;
	}

	/// <summary>Whether a slot still has a checker on, or nothing of its own: what somebody has put there since is not to be replaced.</summary>
	static bool Waits( ModelRenderer r, int index ) => !r.Materials.HasOverride( index ) || r.Materials.GetOverride( index ) is not { } worn || standins.TryGetValue( worn, out _ );

	static void Visit( ModelRenderer r, Round round )
	{
		if ( !r.IsValid() || r.Model is not { } model ) return;
		if ( !round.SlotsOf.TryGetValue( model, out var slots ) )
		{
			slots = new(); var mats = model.Materials;
			for ( int i = 0; i < mats.Length; i++ ) if ( mats[i] is not null && standins.TryGetValue( mats[i], out var p ) ) slots.Add( (i, p) );
			round.SlotsOf[model] = slots;
		}
		foreach ( var (index, own) in slots )
		{
			// what it wears there: a variation's (VisitVaried) or somebody else's, a named checker, or the model's own
			var p = own; if ( r.Materials.HasOverride( index ) && r.Materials.GetOverride( index ) is { } worn && (!standins.TryGetValue( worn, out p ) || p.Dressed) ) continue;
			Wants( round, r, index, p );
		}
		// named checkers a mod maker put on as overrides (Named: a mount material, a Frostbite Material)
		if ( namedCheckers > 0 )
			for ( int i = 0; i < r.Materials.Count; i++ )
				if ( r.Materials.HasOverride( i ) && r.Materials.GetOverride( i ) is { } worn && standins.TryGetValue( worn, out var named ) && named.ResourceName is not null && !slots.Any( s => s.Index == i ) ) Wants( round, r, i, named );
	}

	static void Wants( Round round, ModelRenderer r, int index, Pending p )
	{
		if ( ReadyShader( p.Sm ) is not { } lifted ) { Missing( round, r, p ); return; }   // asked for again after a remount; a failed shader stays the checker
		if ( p.IsPass && lifted.Second is null ) return;   // a second pass the shader turned out not to have
		if ( p.Round == LiftedMaterials.round && p.Real is not null && p.Real.TryGetTarget( out var known ) ) { r.Materials.SetOverride( index, known ); return; }
		Add( round.Jobs, p, p.Sm, host => RealOf( host, p, out _ ), r, index, round.Eye );
	}

	static void VisitVaried( (WeakReference<ModelRenderer> Renderer, int Index, Pending P) w, Round round )
	{
		if ( !w.Renderer.TryGetTarget( out var r ) || !r.IsValid() || !Waits( r, w.Index ) ) { round.Done.Add( w ); return; }
		var (sm, isPass, sub, name) = (w.P.Sm, w.P.IsPass, w.P.Sub, w.P.Name); Material known = null;
		lock ( cache ) if ( dressed.TryGetValue( (sm, isPass, sub), out var worn ) ) worn.TryGetTarget( out known );
		if ( known is not null ) { r.Materials.SetOverride( w.Index, known ); round.Done.Add( w ); return; }
		if ( ReadyShader( sm ) is null ) { Missing( round, r, w.P ); return; }
		Add( round.Jobs, (sm, isPass, sub), sm, host => Ready( host, sm, name, isPass, sub ), r, w.Index, round.Eye );
	}

	static FrostbiteShaders.Lifted ReadyShader( SectionMaterial sm ) =>
		sm?.ShaderName is not null && FrostbiteShaders.Get( sm.ShaderName ) is { IsCompletedSuccessfully: true, Result: { Shader: not null } lifted } ? lifted : null;

	static void Missing( Round round, ModelRenderer r, Pending p )
	{
		if ( p.Sm?.ShaderName is not { } shader ) return;
		var box = r.Bounds; float size = box.Size.Length;
		round.Missing[shader] = round.Missing.GetValueOrDefault( shader ) + size / MathF.Max( size, box.ClosestPoint( round.Eye ).Distance( round.Eye ) + 1 );
	}

	static Job Add( Dictionary<object, Job> jobs, object key, SectionMaterial sm, Func<GameMount, Material> make, ModelRenderer r, int index, Vector3 eye )
	{
		if ( !jobs.TryGetValue( key, out var job ) ) jobs[key] = job = new() { Key = key, Sm = sm, Make = make };
		job.On.Add( (r, index) ); job.Near = MathF.Min( job.Near, r.Bounds.ClosestPoint( eye ).Distance( eye ) ); return job;
	}

	/// <summary>What players have spawned, before anything else.</summary>
	static void Spawned( Look look, Scene scene )
	{
		Round few = null;
		foreach ( var thing in scene.GetAllComponents<Prop>() ) foreach ( var r in thing.GetComponents<ModelRenderer>() ) Visit( r, few ??= new() { Eye = scene.Camera?.WorldPosition ?? Vector3.Zero } );
		if ( few is null || few.Jobs.Count == 0 ) return;
		foreach ( var job in few.Jobs.Values )
		{
			int at = look.Jobs.FindIndex( j => Equals( j.Key, job.Key ) ); if ( at == 0 ) continue;
			if ( at > 0 ) { var known = look.Jobs[at]; look.Jobs.RemoveAt( at ); foreach ( var on in job.On ) if ( !known.On.Contains( on ) ) known.On.Add( on ); look.Jobs.Insert( 0, known ); }
			else look.Jobs.Insert( 0, job );
		}
	}

	/// <summary>Begins reading what a material needs and nobody has in memory.</summary>
	static TextureReads ReadAhead( Look look, GameMount host, SectionMaterial sm )
	{
		var reads = new TextureReads(); if ( ReadyShader( sm ) is not { } lifted ) return reads;
		var others = look.Jobs.Where( j => j.Reads is not null ).Select( j => j.Reads ).ToArray(); int longest = TextureAssetLoader.Longest;
		foreach ( var drawing in new[] { lifted.Main, lifted.Second } )
		{
			if ( drawing is null ) continue;
			foreach ( var (input, asset) in TexturesOf( sm, drawing ) )
			{
				if ( string.IsNullOrEmpty( asset ) || IsFilePath( asset ) ) continue;
				if ( input.Array ) { if ( !TextureArrays.Has( asset ) ) reads.Want( TextureArrays.ReadKey( asset ), () => TextureArrays.Read( host, asset, longest ), others ); }
				else if ( !host.HasTexture( asset ) ) reads.Want( TextureAssetLoader.ReadKey( asset ), () => TextureAssetLoader.Read( host, asset, longest ), others );
			}
		}
		reads.Begin(); return reads;
	}

	/// <summary>The textures a material's shader is given: the material's own by the shader's names, else what the shader itself names. Volumes and the live screen are engine inputs.</summary>
	static IEnumerable<(Tex Input, string Asset)> TexturesOf( SectionMaterial sm, FrostbiteShaders.Drawing d )
	{
		var given = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (parameter, texture) in sm.AllTextures ) given[parameter] = texture;
		foreach ( var t in d.Textures ) if ( !t.Volume && t.Name != "g_lmsAlbedoTexture" ) yield return (t, given.TryGetValue( t.Name, out var g ) ? g : t.Asset?.ToLowerInvariant());
	}

	static Material Bind( GameMount host, SectionMaterial sm, FrostbiteShaders.Drawing d, string name, bool copy = false ) => Fill( Material.Create( name, d.Shader ), host, sm, d, name, copy );

	// ---------------------------------------------------------------- where a shader keeps its inputs

	/// <summary>The rows of values of a material whose shader came in a pack (ShaderPack): there a value has no name of its own, only a place in a row.</summary>
	sealed class Slots
	{
		public readonly PackPlace Place; readonly float[][] rows;
		public Slots( PackPlace place ) { Place = place; rows = Enumerable.Range( 0, place.Rows ).Select( _ => new float[4] ).ToArray(); Reset(); }
		/// <summary>What the shader itself says, where a material names nothing.</summary>
		public void Reset() { foreach ( var v in Place.Values.Values ) for ( int k = 0; k < v.Count; k++ ) rows[v.Row][v.At + k] = v.Default[k]; }
		/// <summary>Changes a value here; the row it is in, or -1 for one the shader does not have.</summary>
		public int Put( string name, params ReadOnlySpan<float> value )
		{
			if ( !Place.Values.TryGetValue( name, out var v ) ) return -1;
			for ( int k = 0; k < v.Count; k++ ) rows[v.Row][v.At + k] = k < value.Length ? value[k] : 0f;
			return v.Row;
		}
		public void Give( Material material, int row ) { var r = rows[row]; material.Set( ShaderPack.Row( row ), new Vector4( r[0], r[1], r[2], r[3] ) ); }
		public void Give( Material material ) { material.Set( ShaderPack.Program, (float)Place.Program ); for ( int k = 0; k < rows.Length; k++ ) Give( material, k ); }
	}
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Material, Slots> packed = new();

	/// <summary>Sets one of the game shader's values on a lifted material by the name it has in the game, wherever the material's shader keeps it.</summary>
	public static void Set( Material material, string name, Vector4 value )
	{
		if ( material is null ) return;
		if ( !packed.TryGetValue( material, out var slots ) ) { material.Set( name, value ); return; }
		if ( slots.Put( name, value.x, value.y, value.z, value.w ) is >= 0 and var row ) slots.Give( material, row );
	}

	/// <summary>
	/// Sets a material up as the game material says (Bind's work, on a material that exists: a Frostbite Material edited in the editor keeps its
	/// object and takes the new values in place, its shader unchanged).
	/// </summary>
	static Material Fill( Material material, GameMount host, SectionMaterial sm, FrostbiteShaders.Drawing d, string name, bool copy = false )
	{
		var (shader, _, parameters, translucent, alphaTest, engineFlags, place) = d;
		if ( !copy && parameters.Any( p => !p.IsArray && p.Name == Glow ) ) glows.AddOrUpdate( material, new() { Make = who => Bind( Live( host ), sm, d, $"{name}_glow{who}", true ) } );
		if ( !copy && parameters.Any( p => !p.IsArray && p.Name == Dimmer ) ) dimmable.AddOrUpdate( material, new() { Make = group => Bind( Live( host ), sm, d, $"{name}_group{group}", true ) } );
		if ( !copy && host?.OwnLightParameter is { } ownLight && parameters.Any( p => p.Name == ownLight ) ) lights.AddOrUpdate( material, new() { Make = who => Bind( Live( host ), sm, d, $"{name}_light{who}", true ) } );
		if ( !copy && parameters.Any( p => p.Name == Shining ) ) living.AddOrUpdate( material, new() { Make = _ => { var m = Bind( Live( host ), sm, d, name + "_dead", true ); Set( m, Shining, Vector4.Zero ); return m; } } );
		// Borealis puts a runtime material's draws in the translucent layer, and keeps them out of the depth prepass, only for
		// its shader's own feature (LiftContext.EngineFeatures). Without it glass counted as solid: it filled the depth buffer,
		// and the solid things behind it failed their depth test and left holes the fog then filled (measured 2026-12-15).
		if ( translucent ) material.SetFeature( "F_TRANSLUCENT", 1 );
		if ( alphaTest ) material.SetFeature( "F_ALPHA_TEST", 1 );
		// The scene object's flags come from attributes instead, which a .vmat compiles in and a runtime material lacks.
		if ( translucent ) material.Attributes.Set( "translucent", 1 );
		if ( alphaTest ) material.Attributes.Set( "alphatest", 1 );
		foreach ( var flag in engineFlags ) material.Attributes.Set( flag, 1 );
		made.Add( (new( material ), shader, translucent, alphaTest) );

		Slots slots = null; if ( place is not null ) { slots = packed.GetValue( material, _ => new( place ) ); slots.Reset(); }
		// by the shader's own names, or in the places a pack has for them
		void Number( string name, float v ) { if ( slots is null ) material.Set( name, v ); else slots.Put( name, v ); }
		void Four( string name, Vector4 v ) { if ( slots is null ) material.Set( name, v ); else slots.Put( name, v.x, v.y, v.z, v.w ); }
		void Switch( string name, bool v ) { if ( slots is null ) material.Set( name, v ); else slots.Put( name, v ? 1f : 0f ); }

		int arrays = 0, bound = 0; var held = new List<Texture>();
		foreach ( var (t, asset) in TexturesOf( sm, d ) )
		{
			if ( t.Array )
			{
				arrays++; if ( IsFilePath( asset ) ) continue;   // a file cannot be a slice of the game's arrays
				var array = string.IsNullOrEmpty( asset ) ? default : TextureArrays.Load( host, asset );
				if ( !array.Texture.IsValid() ) continue;
				Number( Overlays.RuntimeIndex( t ), array.Texture.Index );
				Number( Overlays.RuntimeSrgb( t ), array.Srgb ? 1f : 0f );
				held.Add( array.Texture ); bound++;
				continue;
			}
			if ( string.IsNullOrEmpty( asset ) ) continue;
			var texture = IsFilePath( asset ) ? Texture.Load( asset, false ) : host.LoadTexture( asset );
			if ( texture is null || !texture.IsValid ) continue;
			if ( slots is null ) material.Set( "g_t" + t.Name, texture ); else if ( place.Textures.TryGetValue( t.Name, out var slot ) ) material.Set( slot, texture );
		}

		if ( arrays > 0 ) Switch( "MeTextureArraysBound", bound == arrays );
		TextureArrays.KeepAlive( material, held );   // an index alone would let them be collected

		foreach ( var p in parameters )
		{
			if ( p.IsArray )
			{
				if ( !sm.Arrays.TryGetValue( p.Key, out var rows ) ) continue;
				if ( p.Name.EndsWith( "Slice" ) )
				{
					// which slice each sub-material takes: eight numbers, two float4s in the shader
					float S( int i ) => i < rows.Length && rows[i].Length > 0 ? rows[i][0] : 0f;
					Four( $"Me{p.Name}03", new Vector4( S( 0 ), S( 1 ), S( 2 ), S( 3 ) ) );
					Four( $"Me{p.Name}47", new Vector4( S( 4 ), S( 5 ), S( 6 ), S( 7 ) ) );
					continue;
				}
				for ( int i = 0; i < Math.Min( p.Count, rows.Length ); i++ ) Four( p.Name + "_" + i, Vec4( rows[i] ) );
				continue;
			}
			if ( p.IsBool ) { if ( sm.Bools.TryGetValue( p.Key, out var b ) ) Switch( p.Name, b ); continue; }
			if ( host?.CodeValues is { } byCode && byCode.TryGetValue( p.Name, out var given ) ) { Four( p.Name, given ); continue; }
			if ( !sm.Vectors.TryGetValue( p.Key, out var v ) || v.Length == 0 ) continue;
			if ( slots is not null ) { slots.Put( p.Name, v ); continue; }
			switch ( p.Type )
			{
				case "float": material.Set( p.Name, v[0] ); break;
				case "float2": material.Set( p.Name, new Vector2( v[0], At( v, 1 ) ) ); break;
				case "float3": material.Set( p.Name, new Vector3( v[0], At( v, 1 ), At( v, 2 ) ) ); break;
				default: material.Set( p.Name, Vec4( v ) ); break;
			}
		}
		slots?.Give( material );
		return material;
	}

	// ---------------------------------------------------------------- lamps that glow by the hour

	/// <summary>How bright a fitting's own glow is. The game sets it for each lamp by itself, which a runtime material's shader does not take (tested 2026-12-17).</summary>
	public const string Dimmer = "EmissiveDimmer";
	sealed class Dimmable { public Func<int, Material> Make; public readonly Dictionary<int, WeakReference<Material>> Groups = new(); public readonly Dictionary<int, GameMount> By = new(); }

	/// <summary>
	/// The mount a copy is to load its textures with: the one that made the material, or, once that has been retired (a code hotload or a remount shuts it
	/// down and its files are gone), the one there is now. The copy-makers outlive it in static tables: 97 of 114 of them held a retired mount on
	/// 2026-12-19, every texture load threw (Frostbite was null), and the dead copies came out without a single texture (the user's dark corpses).
	/// </summary>
	static GameMount Live( GameMount host ) => host?.Frostbite is not null ? host : GameMount.Mounted as GameMount ?? host;
	static GameMount Now => GameMount.Mounted as GameMount;
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Material, Dimmable> dimmable = new();

	/// <summary>The same material for the lamps of one light group, to be dimmed with it. Null where the shader has no dimmer, and for one that already is such a copy.</summary>
	public static Material Dimmed( Material material, int group )
	{
		if ( material is null || !dimmable.TryGetValue( material, out var kind ) ) return null;
		lock ( cache )
		{
			if ( kind.Groups.TryGetValue( group, out var known ) && known.TryGetTarget( out var copy ) && kind.By.GetValueOrDefault( group ) is { Frostbite: not null } ) return copy;
			copy = kind.Make( group ); kind.Groups[group] = new( copy ); kind.By[group] = Now; return copy;
		}
	}

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Material, Dimmable> lights = new(); static int lit;
	/// <summary>What a ShaderParameterEntityData sets on one object (handle 3420929859, "emissivecolor"): a security camera's glow by its state.</summary>
	public const string Glow = "EmissiveColor";
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Material, Dimmable> glows = new(); static int glowing;
	/// <summary>The same material for one object alone, whose glow is set by itself. Null where the shader has no EmissiveColor, and for a checker.</summary>
	public static Material OwnGlow( Material material ) => material is not null && glows.TryGetValue( material, out var kind ) ? kind.Make( ++glowing ) : null;
	/// <summary>The same material for one projection alone, whose light goes its own way. Null for any other material.</summary>
	public static Material OwnLight( Material material ) => material is not null && lights.TryGetValue( material, out var kind ) ? kind.Make( ++lit ) : null;

	/// <summary>What the characters' shaders multiply their glow with (the health component's IsAlive): nothing on them shines once they are dead.</summary>
	const string Shining = "isAlive"; static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Material, Dimmable> living = new();
	public static Material Dead( Material material )
	{
		if ( material is null || !living.TryGetValue( material, out var kind ) ) return null;
		lock ( cache ) { if ( kind.Groups.TryGetValue( 0, out var known ) && known.TryGetTarget( out var m ) && kind.By.GetValueOrDefault( 0 ) is { Frostbite: not null } ) return m; m = kind.Make( 0 ); kind.Groups[0] = new( m ); kind.By[0] = Now; return m; }
	}

	static float At( float[] v, int i ) => i < v.Length ? v[i] : 0f;
	static Vector4 Vec4( float[] v ) => new( At( v, 0 ), At( v, 1 ), At( v, 2 ), At( v, 3 ) );
}
