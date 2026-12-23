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
			var main = Bind( host, sm, lifted.Shader, lifted.Textures, lifted.Params, name, lifted.Translucent, lifted.AlphaTest, lifted.EngineFlags );
			var pass = lifted.Pass is null ? null : Bind( host, sm, lifted.Pass, lifted.PassTextures, lifted.PassParams, name + "_pass", lifted.PassTranslucent, lifted.PassAlphaTest, lifted.PassEngineFlags );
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
		var l = task.Result; return Bind( host, sm, l.Shader, l.Textures, l.Params, resourceName, l.Translucent, l.AlphaTest, l.EngineFlags );
	}

	/// <summary>
	/// The new values of a named material in place (a Frostbite Material edited in the editor): true if done, false if its shader is not the one
	/// that material was made with (then a new one has to be made) or is not ready.
	/// </summary>
	public static bool Refill( GameMount host, Material material, SectionMaterial sm )
	{
		if ( material is null || sm?.ShaderName is null || FrostbiteShaders.Get( sm.ShaderName ) is not { IsCompletedSuccessfully: true } task || task.Result.Shader is not { } shader ) return false;
		if ( standins.TryGetValue( material, out _ ) || !made.Any( m => m.Shader == shader && m.Material.TryGetTarget( out var x ) && x == material ) ) return false;
		var l = task.Result; Fill( material, host, sm, shader, l.Textures, l.Params, material.Name, l.Translucent, l.AlphaTest, l.EngineFlags ); return true;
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

	static int DressWaiting( GameMount host, Action<ModelRenderer, Pending> stillMissing )
	{
		List<(WeakReference<ModelRenderer> Renderer, int Index, Pending P)> all;
		lock ( cache ) { if ( waiting.Count == 0 ) return 0; all = waiting.ToList(); waiting.Clear(); }
		int done = 0; var left = new List<(WeakReference<ModelRenderer>, int, Pending)>();
		foreach ( var w in all )
		{
			if ( !w.Renderer.TryGetTarget( out var r ) || !r.IsValid() ) continue;
			if ( Ready( host, w.P.Sm, w.P.Name, w.P.IsPass, w.P.Sub ) is { } material ) { r.Materials.SetOverride( w.Index, material ); done++; }
			else { left.Add( w ); stillMissing( r, w.P ); }
		}
		lock ( cache ) waiting.AddRange( left );
		return done;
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
		public int Seen = -1; public double At = double.NegativeInfinity;   // the finished count at the last sweep and when it ran (RealTime.Now; a stored RealTimeSince has 16 s steps)
		public double Props = double.NegativeInfinity; public int Many = int.MaxValue;   // when what players have spawned was last looked through, and how many renderers there are in all
		public FrostbiteShaderCompileIndicator Indicator;                            // checked rather than made once: one made while the city was still loading did not survive it
	}

	// Alive as long as the scene. As a dictionary this kept the last city anybody left, with everything in it, in memory
	// until another scene asked for materials (s&box said so: "still referenced 30 s after it was destroyed", 2026-12-16).
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Scene, Look> looks = new();

	/// <summary>
	/// Sweep a scene after each finished shader, and every few seconds anyway (checkers placed after the last one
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
		double now = RealTime.Now;
		// what somebody has just spawned need not wait for the round through the whole city
		if ( now - look.Props >= 0.2 && GameMount.Mounted is GameMount { Frostbite: not null } host ) { look.Props = now; foreach ( var thing in scene.GetAllComponents<Prop>() ) foreach ( var r in thing.GetComponents<ModelRenderer>() ) Settle( host, r ); }
		if ( now - look.At < 0.5 || (FrostbiteShaders.Finished == look.Seen && now - look.At < (look.Many < 3000 ? 0.5 : 4)) ) return;
		look.Seen = FrostbiteShaders.Finished; look.At = now;
		if ( GameMount.Mounted is GameMount mount && mount.Frostbite is not null ) { Sweep( scene, mount ); look.Many = scene.GetAllComponents<ModelRenderer>().Count(); }
	}
	/// <summary>
	/// Every renderer in the scene whose model holds checkers: override each slot whose shader is now ready with the
	/// real material. Cheap when nothing changed, so it can run often.
	/// </summary>
	public static int Sweep( Scene scene, GameMount host )
	{
		if ( !Enabled || scene is null || host is null ) return 0;
		var slotsOf = new Dictionary<Model, List<(int Index, Pending P)>>();
		// what is still missing, by how much of the view it takes up: the order shaders compile in (FrostbiteShaders.Turn)
		var missing = new Dictionary<string, float>( StringComparer.OrdinalIgnoreCase ); var eye = scene.Camera?.WorldPosition ?? Vector3.Zero;
		void Missing( ModelRenderer r, Pending p )
		{
			var box = r.Bounds; float size = box.Size.Length;
			missing[p.Sm.ShaderName] = missing.GetValueOrDefault( p.Sm.ShaderName ) + size / MathF.Max( size, box.ClosestPoint( eye ).Distance( eye ) + 1 );
		}
		int swapped = DressWaiting( host, Missing );
		foreach ( var r in scene.GetAllComponents<ModelRenderer>() )
		{
			var model = r.Model;
			if ( model is null ) continue;
			if ( !slotsOf.TryGetValue( model, out var slots ) )
			{
				slots = new();
				var mats = model.Materials;
				lock ( cache )
					for ( int i = 0; i < mats.Length; i++ )
						if ( mats[i] is not null && standins.TryGetValue( mats[i], out var p ) ) slots.Add( (i, p) );
				slotsOf[model] = slots;
			}
			foreach ( var (index, p) in slots )
			{
				if ( r.Materials.HasOverride( index ) && (!standins.TryGetValue( r.Materials.GetOverride( index ), out var worn ) || worn.Dressed) ) continue;   // done, or a variation's
				var material = RealOf( host, p, out bool ready ); if ( !ready ) { Missing( r, p ); continue; }   // asks for it again after a remount; a failed shader stays the checker
				if ( material is null || r.Materials.GetOverride( index ) == material ) continue;
				r.Materials.SetOverride( index, material );
				swapped++;
			}
		}
		// named checkers a mod maker put on as overrides (Named: a mount material, a Frostbite Material): the real one in their place
		if ( namedCheckers > 0 )
			foreach ( var r in scene.GetAllComponents<ModelRenderer>() )
				for ( int i = 0; i < r.Materials.Count; i++ )
				{
					if ( !r.Materials.HasOverride( i ) || r.Materials.GetOverride( i ) is not { } worn || !standins.TryGetValue( worn, out var wp ) || wp.ResourceName is null ) continue;
					if ( RealOf( host, wp, out bool ok ) is { } own && ok ) { r.Materials.SetOverride( i, own ); swapped++; } else Missing( r, wp );
				}
		FrostbiteShaders.SetWanted( missing );
		return swapped;
	}
	static Material Bind( GameMount host, SectionMaterial sm, Shader shader, List<Tex> textures, List<Param> parameters, string name, bool translucent, bool alphaTest, string[] engineFlags, bool copy = false )
		=> Fill( Material.Create( name, shader ), host, sm, shader, textures, parameters, name, translucent, alphaTest, engineFlags, copy );

	/// <summary>
	/// Sets a material up as the game material says (Bind's work, on a material that exists: a Frostbite Material edited in the editor keeps its
	/// object and takes the new values in place, its shader unchanged).
	/// </summary>
	static Material Fill( Material material, GameMount host, SectionMaterial sm, Shader shader, List<Tex> textures, List<Param> parameters, string name, bool translucent, bool alphaTest, string[] engineFlags, bool copy = false )
	{
		if ( !copy && parameters.Any( p => !p.IsArray && p.Name == Glow ) ) glows.AddOrUpdate( material, new() { Make = who => Bind( Live( host ), sm, shader, textures, parameters, $"{name}_glow{who}", translucent, alphaTest, engineFlags, true ) } );
		if ( !copy && parameters.Any( p => !p.IsArray && p.Name == Dimmer ) ) dimmable.AddOrUpdate( material, new() { Make = group => Bind( Live( host ), sm, shader, textures, parameters, $"{name}_group{group}", translucent, alphaTest, engineFlags, true ) } );
		if ( !copy && host?.OwnLightParameter is { } ownLight && parameters.Any( p => p.Name == ownLight ) ) lights.AddOrUpdate( material, new() { Make = who => Bind( Live( host ), sm, shader, textures, parameters, $"{name}_light{who}", translucent, alphaTest, engineFlags, true ) } );
		if ( !copy && parameters.Any( p => p.Name == Shining ) ) living.AddOrUpdate( material, new() { Make = _ => { var m = Bind( Live( host ), sm, shader, textures, parameters, name + "_dead", translucent, alphaTest, engineFlags, true ); m.Set( Shining, 0f ); return m; } } );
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
		var given = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (parameter, texture) in sm.AllTextures ) given[parameter] = texture;

		int arrays = 0, bound = 0; var held = new List<Texture>();
		foreach ( var t in textures )
		{
			// volumes and the live screen are engine inputs
			if ( t.Volume || t.Name == "g_lmsAlbedoTexture" ) continue;
			string asset = given.TryGetValue( t.Name, out var g ) ? g : t.Asset?.ToLowerInvariant();
			if ( t.Array )
			{
				arrays++; if ( IsFilePath( asset ) ) continue;   // a file cannot be a slice of the game's arrays
				var array = string.IsNullOrEmpty( asset ) ? default : TextureArrays.Load( host, asset );
				if ( !array.Texture.IsValid() ) continue;
				material.Set( Overlays.RuntimeIndex( t ), (float)array.Texture.Index );
				material.Set( Overlays.RuntimeSrgb( t ), array.Srgb ? 1f : 0f );
				held.Add( array.Texture ); bound++;
				continue;
			}
			if ( string.IsNullOrEmpty( asset ) ) continue;
			var texture = IsFilePath( asset ) ? Texture.Load( asset, false ) : host.LoadTexture( asset );
			if ( texture is not null && texture.IsValid ) material.Set( "g_t" + t.Name, texture );
		}

		if ( arrays > 0 ) material.Set( "MeTextureArraysBound", bound == arrays );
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
					material.Set( $"Me{p.Name}03", new Vector4( S( 0 ), S( 1 ), S( 2 ), S( 3 ) ) );
					material.Set( $"Me{p.Name}47", new Vector4( S( 4 ), S( 5 ), S( 6 ), S( 7 ) ) );
					continue;
				}
				for ( int i = 0; i < Math.Min( p.Count, rows.Length ); i++ ) material.Set( p.Name + "_" + i, Vec4( rows[i] ) );
				continue;
			}
			if ( p.IsBool ) { if ( sm.Bools.TryGetValue( p.Key, out var b ) ) material.Set( p.Name, b ); continue; }
			if ( !sm.Vectors.TryGetValue( p.Key, out var v ) || v.Length == 0 ) continue;
			switch ( p.Type )
			{
				case "float": material.Set( p.Name, v[0] ); break;
				case "float2": material.Set( p.Name, new Vector2( v[0], At( v, 1 ) ) ); break;
				case "float3": material.Set( p.Name, new Vector3( v[0], At( v, 1 ), At( v, 2 ) ) ); break;
				default: material.Set( p.Name, Vec4( v ) ); break;
			}
		}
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
