using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.Base;

/// <summary>
/// A Frostbite 3 game read straight from the player's own Steam install: the part every such game shares. The install's index and
/// materials; its meshes, textures, blueprints, sounds, surfaces and levels as s&amp;box resources; the shaders lifted on the player's
/// machine; and what the shared components ask of their mount. Nothing is converted ahead of time and nothing from the game ships with
/// the mount. A game derives from it and adds its own - its app id, its <see cref="GameProfile"/>, and the systems only it has
/// (Catalyst: Frostbite3.MirrorsEdgeCatalyst.CatalystMount) - as Facepunch's engine mounts do (UnrealEngine2.Base.GameMount).
/// </summary>
public abstract class GameMount : BaseGameMount
{
	/// <summary>The game's Steam app id.</summary>
	protected abstract long AppId { get; }
	/// <summary>What the game does its own way, for the engine readers.</summary>
	protected abstract GameProfile Profile { get; }
	public override long? SteamAppId => AppId;

	const uint MeshSetResType = 0x49B156D4;
	internal const uint TextureResType = 0x6BDE20BA;

	internal BaseFileSystem FileSystem { get; private set; }
	internal FrostbiteFileSystem Frostbite { get; private set; }

	static GameMount found;
	/// <summary>
	/// The Frostbite game that is mounted, for shared code that runs outside any one model (the scene systems, the shader queue): with
	/// one Frostbite game mounted at a time, as now, that one. Kept between asks, and checked against the mount directory each time, so a
	/// remount or a code hotload hands out the live one.
	/// </summary>
	public static GameMount Mounted
	{
		get
		{
			if ( found is { } known && Sandbox.Mounting.Directory.Get( known.Ident ) == known ) return known;
			return found = Sandbox.Mounting.Directory.GetAll().Select( i => Sandbox.Mounting.Directory.Get( i.Ident ) ).OfType<GameMount>().OrderByDescending( m => m.IsMounted ).FirstOrDefault();
		}
	}

	protected override void Initialize( InitializeContext context )
	{
		if ( !context.IsAppInstalled( AppId ) ) return;
		FileSystem = context.GetFileSystem( AppId );
		IsInstalled = FileSystem is not null && FileSystem.FileExists( "Data/layout.toc" );
	}

	protected override Task Mount( MountContext context )
	{
		if ( !IsInstalled ) return Task.CompletedTask;

		var started = DateTime.UtcNow;
		Frostbite = new FrostbiteFileSystem( new MountFiles( FileSystem ), Profile );
		Frostbite.Load();
		var indexed = DateTime.UtcNow;

		// External pointers name partitions by guid; materials need them resolved.
		Frostbite.BuildGuidIndex();
		Materials = new MaterialLibrary( Frostbite );
		Materials.Build();
		lock ( fallbackLock ) fallback = null; textureShelf.Clear(); modelShelf.Clear();
		// Shaders too: these tables are static and outlive a code hotload, so the running game would go on drawing with what an
		// older version of the mount made (2026-12-15: hours of light map work on shaders from that morning). What has not
		// changed comes back from s&box's disk cache in a moment.
		ClearStatics();

		// One model per MeshSet. The res shares its name with the mesh EBX (".../x_mesh").
		int models = 0, textures = 0;
		foreach ( var res in Frostbite.Res.Values )
		{
			if ( res.ResType == MeshSetResType )
			{
				// Raw meshes stay browsable for developers; the spawn menu shows blueprints instead.
				context.Add( ResourceType.Model, res.Name, new MeshSetModelLoader( res.Name ) { Flags = ResourceFlags.DeveloperOnly } );
				models++;
			}
			else if ( res.ResType == TextureResType )
			{
				// texture res names are their TextureAsset names
				context.Add( ResourceType.Texture, res.Name, new TextureAssetLoader( res.Name ) { Flags = ResourceFlags.DeveloperOnly } );
				textures++;
			}
		}

		// every mesh's game materials as materials of their own, for making things with them (SectionMaterialLoader, 2026-12-22): next to
		// the mesh, <mesh>/<slot>_<diffuse or shader>.vmat. 14,754 slots of 6,653 meshes; reading them all takes well under a second
		int materials = 0;
		foreach ( var (name, rootType) in Frostbite.EbxRootType )
		{
			if ( rootType is not ("RigidMeshAsset" or "SkinnedMeshAsset" or "CompositeMeshAsset") ) continue;
			try
			{
				if ( Frostbite.ReadEbx( name ) is not { Root: not null } mesh ) continue;
				foreach ( var (slot, path) in SectionMaterialLoader.Paths( Materials, name, mesh ) ) { context.Add( ResourceType.Material, path, new SectionMaterialLoader( name, slot ) { Flags = ResourceFlags.DeveloperOnly } ); materials++; }
			}
			catch ( Exception ex ) { Log.Warning( $"{LogName}: materials of {name}: {ex.Message}" ); }
		}

		// the project's Frostbite Materials as materials: mount://<ident>/fbmat/<their path>.vmat, resolved when asked for (FrostbiteMaterial.cs)
		context.Add( ResourceType.Text, FrostbiteMaterialFolder.Folder, new FrostbiteMaterialFolder() { Flags = ResourceFlags.DeveloperOnly } );

		// One prefab (and its model) per ObjectBlueprint: the game's placeable objects, with their
		// own collision. 6,557 of 6,562 place a mesh; the other five fail when opened.
		int blueprints = 0;
		foreach ( var (name, rootType) in Frostbite.EbxRootType )
		{
			// cloth too, but not the characters' hair and jackets: those hang on a body
			if ( rootType != "ObjectBlueprint" && (rootType != "ClothObjectBlueprint" || name.StartsWith( "characters/", StringComparison.OrdinalIgnoreCase )) ) continue;
			// Visible: Sandbox's Mounts tab lists non-developer models only (MountContent.razor) and
			// spawns them as Props using the model's own collision. Prefabs never show there.
			var modelLoader = new BlueprintModelLoader( name );
			context.Add( ResourceType.Model, name, modelLoader );
			var title = name[(name.LastIndexOf( '/' ) + 1)..];
			context.Add( ResourceType.PrefabFile, name + ".prefab", BlueprintPrefab( name, modelLoader, title ) );
			blueprints++;
		}

		// what only the game has (Catalyst: its enemies, Faith, her footsteps)
		MountGame( context );

		// Sounds, one event per wave with all its variations, and the physics materials as surfaces.
		int sounds = 0;
		foreach ( var (name, rootType) in Frostbite.EbxRootType )
		{
			if ( rootType != "SoundWaveAsset" ) continue;
			context.Add( ResourceType.GameResource, name + ".sound", new SoundWaveLoader( name ) { Flags = ResourceFlags.DeveloperOnly } );
			sounds++;
		}
		PhysicsMaterials = PhysicsMaterials.Read( Frostbite );
		foreach ( var material in PhysicsMaterials.All.Values )
			if ( Surface( material ) is { } surface ) context.Add( ResourceType.GameResource, $"surfaces/material_{material.Index}.surface", surface );
		// the parts of the ragdolls: s&box's flesh, with the grip and bounce the game gives each (MeshSetModelLoader.Flesh)
		foreach ( var f in MeshSetModelLoader.Grips ) foreach ( var r in MeshSetModelLoader.Bounces ) context.Add( ResourceType.GameResource, MeshSetModelLoader.FleshPath( f, r ), new RagdollSurfaceLoader( f, r ) { Flags = ResourceFlags.DeveloperOnly } );

		// Levels as maps. A city streams from its zone streamers (Catalyst's in overridenassets/).
		ZoneStreamers = ZoneStreamer.FindAll( Frostbite );
		VistaSets = VistaSet.FindAll( Frostbite );
		int levels = 0;
		foreach ( var (name, rootType) in Frostbite.EbxRootType )
		{
			if ( rootType != "LevelData" || LevelLoader( name ) is not { } level ) continue;
			context.Add( ResourceType.Scene, name, level );
			levels++;
		}

		Log.Info( $"{LogName}: {Frostbite.Bundles.Count} bundles, {Frostbite.Ebx.Count} ebx indexed in {(indexed - started).TotalMilliseconds:F0} ms; " +
			$"guids + {Materials.DatabaseCount} variation databases in {(DateTime.UtcNow - indexed).TotalMilliseconds:F0} ms; " +
			$"{blueprints} blueprints, {models} meshes, {materials} materials, {textures} textures, {sounds} sounds, {PhysicsMaterials.All.Count} surfaces, {levels} levels, {ZoneStreamers.Count} zone streamers" );
		foreach ( var warning in Frostbite.Warnings )
			Log.Trace( $"{LogName}: {warning}" );

		IsMounted = true;
		return Task.CompletedTask;
	}

	/// <summary>How the mount names itself in the log.</summary>
	protected virtual string LogName => Title;

	/// <summary>What only the game has, mounted after the blueprints and before the sounds. NEVER begin anything asynchronous here (see <see cref="WarmUp"/>).</summary>
	protected virtual void MountGame( MountContext context ) { }
	/// <summary>The prefab of one of the game's ObjectBlueprints; a game can make some of them something else (Catalyst: its crowd people).</summary>
	protected virtual ResourceLoader BlueprintPrefab( string name, BlueprintModelLoader model, string title ) => new BlueprintPrefabLoader( name, model, title );
	/// <summary>A physics material as an s&amp;box surface; null for none. How its sound number sounds is the game's (Catalyst: SurfaceLoader, with Faith's footsteps).</summary>
	protected virtual ResourceLoader Surface( PhysicsMaterial material ) => null;
	/// <summary>A level as a map; null leaves it out. The level component is the game's (Catalyst: CatalystLevel).</summary>
	protected abstract ResourceLoader LevelLoader( string level );

	/// <summary>
	/// What can be made ready before the first scene needs it. Asked for by the first scene that runs (LiftedMaterialSystem), once for
	/// each mount. NEVER begin anything asynchronous in Mount itself: s&amp;box runs that in a queue of its own which is gone when it
	/// returns, and whatever comes back to it afterwards ends the whole process (it took the user's editor down, 2026-12-17).
	/// </summary>
	internal virtual void WarmUp() { }

	/// <summary>The static tables of the shared systems, and the game's (<see cref="ClearGame"/>): they would hold on to all of a mount.</summary>
	void ClearStatics() { FrostbiteShaders.Clear(); LiftedMaterials.Clear(); FrostbiteFlares.Clear(); FrostbiteOneShots.Clear(); ClearGame(); }
	/// <summary>The game's own static tables (Catalyst: footsteps, enemy clips, bullet holes, effects).</summary>
	protected virtual void ClearGame() { }
	/// <summary>What the game lets go of when it is unmounted.</summary>
	protected virtual void ShutdownGame() { }

	protected override void Shutdown()
	{
		ClearStatics();
		Frostbite?.Cas.CloseArchives();
		Frostbite = null;
		Materials = null; PhysicsMaterials = null; skeletons = null; crowdClips = null; ZoneStreamers = new(); VistaSets = new();
		lock ( fallbackLock ) fallback = null; textureShelf.Clear(); modelShelf.Clear();
		ShutdownGame();
		if ( found == this ) found = null;
	}

	// ---- what the shared code asks of the game

	/// <summary>A model has been made, with the skin its rays meet (a game can keep it: Catalyst's footsteps ask what is underfoot).</summary>
	protected internal virtual void ModelMade( Model model, RaycastSkin skin ) { }
	/// <summary>The face a character's mesh wears, fitted to its skeleton, if the game dresses faces (Catalyst does); null otherwise.</summary>
	protected internal virtual FacePoses.Fitted FaceOn( string mesh, Skeleton skeleton ) => null;
	/// <summary>A material parameter that gives each wearer its own copy of the material, to light it by itself (Catalyst: an Echo's DamageParam, the flash when it is struck); null for none.</summary>
	protected internal virtual string OwnLightParameter => null;
	/// <summary>Values the game's own code gives a shader and no material names, by their names in the shader; null: none.</summary>
	protected internal virtual IReadOnlyDictionary<string, Vector4> CodeValues => null;
	/// <summary>Which of the game's shaders are compiled together (FrostbiteShaders): per pack its shader assets, a "+" behind one for its second pass. The same every time, or nothing s&amp;box keeps of a pack counts the next time.</summary>
	protected internal virtual IReadOnlyList<string[]> ShaderPackTable => Array.Empty<string[]>();
	/// <summary>Values the game's own shaders read that are the same for a whole scene and change while it runs, by the name they are set with (SceneValues). New ones at the end.</summary>
	protected internal virtual IReadOnlyList<string> SceneShaderValues => Array.Empty<string>();
	/// <summary>The face somebody wears whom nothing animates, when the game has one (Catalyst: Face_Idle).</summary>
	protected internal virtual FaceTake IdleFace => null;

	internal MaterialLibrary Materials { get; private set; }
	internal PhysicsMaterials PhysicsMaterials { get; private set; }

	/// <summary>The surface of a physics material, by its number. Main thread.</summary>
	internal Surface GetSurface( int number ) => PhysicsMaterials.All.ContainsKey( number ) ? GameResource.Load<Surface>( $"mount://{Ident}/surfaces/material_{number}.surface" ) : null;

	/// <summary>One of the game's waves as a sound event; null without a name. Main thread.</summary>
	internal SoundEvent LoadSound( string wave ) => wave is null ? null : GameResource.Load<SoundEvent>( $"mount://{Ident}/{wave}.sound" );

	/// <summary>The install's skeletons, read when the first skinned mesh asks.</summary>
	public Skeletons Skeletons { get { lock ( this ) return skeletons ??= new Skeletons( Frostbite ); } }
	Skeletons skeletons;
	/// <summary>What the city's people play, by skeleton. Takes a second to read, when the first skinned mesh asks.</summary>
	public CrowdClips CrowdClips { get { var all = Skeletons; lock ( all ) return crowdClips ??= new CrowdClips( Frostbite, all ); } }
	CrowdClips crowdClips;
	internal List<ZoneStreamer> ZoneStreamers { get; private set; } = new();
	internal List<VistaSet> VistaSets { get; private set; } = new();

	public const string PlaceholderShader = "shaders/mec/placeholder.shader";

	/// <summary>
	/// What every surface wears until its own shader is ready, and always with lifting off (user's call, 2026-12-19): the user's
	/// checker (FallbackTexture) with the game's default normal and RSM. A waiting section wears an identical copy of it, named for
	/// its game material (LiftedMaterials.Checker); with lifting off everything wears this one. It replaced a placeholder per
	/// material that showed the material's own diffuse, and the hand-made building-family shader: split building parts drew black.
	/// </summary>
	internal Material Fallback { get { lock ( fallbackLock ) return fallback ??= MakeFallback(); } }

	/// <summary>The game's shaders (ShaderGraph assets: what its materials name; 714 in Catalyst), sorted, for picking one (Frostbite Material).</summary>
	public IReadOnlyList<string> ShaderAssets => Frostbite?.EbxRootType.Where( x => x.Value == "ShaderGraph" ).Select( x => x.Key ).OrderBy( x => x, StringComparer.OrdinalIgnoreCase ).ToList() ?? new List<string>();
	Material fallback; readonly object fallbackLock = new();
	static int fallbacks;

	Material MakeFallback()
	{
		var material = Material.Create( $"catalyst_fallback_{++fallbacks}", PlaceholderShader );
		if ( FallbackTexture.Get() is { } checker ) { material.Set( "g_tChecker", checker ); material.Set( "g_flHasChecker", 1f ); }
		if ( LoadTexture( "_corepbr/textures/t_default_n" ) is { } normal ) { material.Set( "g_tNormal", normal ); material.Set( "g_flHasNormal", 1f ); }
		if ( LoadTexture( "_corepbr/textures/t_default_rsm" ) is { } rsm ) { material.Set( "g_tRsm", rsm ); material.Set( "g_flHasRsm", 1f ); }
		return material;
	}
	readonly Dictionary<string, string[]> shadersOfModel = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The Frostbite shaders a mount model draws with (mount://&lt;ident&gt;/&lt;blueprint or mesh&gt;.vmdl), so a caller can have them lifted before the model is built.
	/// </summary>
	internal string[] ShadersOfModel( string path )
	{
		string prefix = $"mount://{Ident}/";
		string asset = path.StartsWith( prefix ) ? path[prefix.Length..] : path;
		if ( asset.EndsWith( ".vmdl" ) ) asset = asset[..^5];
		lock ( shadersOfModel ) if ( shadersOfModel.TryGetValue( asset, out var known ) ) return known;

		var result = new List<string>();
		try
		{
			string mesh = Frostbite.Res.ContainsKey( asset ) ? asset : Blueprints.Resolve( Frostbite, asset )?.MeshName;
			var ebx = mesh is null ? null : Frostbite.ReadEbx( mesh );
			if ( ebx?.Root is not null )
			{
				int count = ebx.Root.List( "Materials" ).Count;
				for ( int i = 0; i < count; i++ )
				{
					var sm = Materials.Resolve( ebx, i );
					if ( sm.ShaderName is not null && !result.Contains( sm.ShaderName ) ) result.Add( sm.ShaderName );
				}
			}
		}
		catch ( Exception ex ) { Log.Warning( $"{LogName}: shaders of {asset}: {ex.Message}" ); }
		var array = result.ToArray();
		lock ( shadersOfModel ) shadersOfModel[asset] = array;
		return array;
	}

	readonly WeakShelf<Texture> textureShelf = new();
	readonly WeakShelf<Model> modelShelf = new();

	/// <summary>
	/// One of the game's textures, for as long as a material holds it. Not by its mount:// path: s&amp;box's loader for that keeps
	/// what it has loaded until the mount closes. Null when it cannot be read.
	/// </summary>
	Texture noise; bool noNoise;
	/// <summary>The game's volume of noise, which a handful of its shaders drift through things (projections, light shafts, lasers).</summary>
	internal Texture Noise
	{
		get
		{
			if ( noise.IsValid() || noNoise || Frostbite is null ) return noise; noNoise = true;
			if ( !Frostbite.Res.TryGetValue( "shaders/utilities/perlinnoise/perlinnoisevolume", out var res ) ) return null; var t = TextureResource.Read( Frostbite.Read( res ), res.ResMeta );
			if ( t.Type != TextureType.Tex3D || TextureFormats.FromRenderFormat( t.PixelFormat ) is not { Name: "R8_UNORM" } || !Frostbite.Chunks.TryGetValue( t.ChunkId, out var chunk ) ) return null;
			var one = Frostbite.Read( chunk ); int count = t.Width * t.Height * t.Depth; if ( one.Length < count ) return null;
			var data = new byte[count * 4]; for ( int i = 0; i < count; i++ ) data[i * 4] = data[i * 4 + 1] = data[i * 4 + 2] = data[i * 4 + 3] = one[i];
			noNoise = false; return noise = Texture.CreateVolume( t.Width, t.Height, t.Depth, ImageFormat.RGBA8888 ).WithName( "catalyst_noise" ).WithData( data ).Finish();
		}
	}

	/// <summary>Whether a texture is in memory, so that LoadTexture has nothing to read.</summary>
	internal bool HasTexture( string textureAsset ) => textureShelf.Find( textureAsset ) is { IsValid: true };

	internal Texture LoadTexture( string textureAsset )
	{
		if ( textureShelf.Find( textureAsset ) is { } known && known.IsValid ) return known;
		try { return textureShelf.Put( textureAsset, TextureAssetLoader.Make( this, textureAsset ) ); }
		catch ( Exception ex ) { Log.Warning( $"{LogName}: texture {textureAsset}: {ex.Message}" ); return null; }
	}

	/// <summary>A blueprint's or a mesh's model, for as long as somebody holds it; likewise. Main thread.</summary>
	/// <param name="mirror">Its mirrored copy, for a placement with a negative determinant (MeshSetModelLoader.AddRenderMeshes): a model of its own.</param>
	internal Model LoadModel( string asset, bool mirror = false )
	{
		string key = mirror ? asset + "|mirrored" : asset;
		if ( modelShelf.Find( key ) is { } known && known.IsValid ) return known;
		string path = $"mount://{Ident}/{asset}{(mirror ? "_mirrored" : "")}.vmdl";
		return modelShelf.Put( key, Frostbite.Res.ContainsKey( asset ) ? MeshSetModelLoader.Make( this, asset, path, mirror: mirror ) : BlueprintModelLoader.Make( this, asset, path, pieces: true, mirror: mirror ) );
	}

	/// <summary>One part of a mesh that is made of many; likewise.</summary>
	internal Model LoadPart( string mesh, int part )
	{
		string name = $"{mesh}#{part}"; if ( modelShelf.Find( name ) is { } known && known.IsValid ) return known;
		return modelShelf.Put( name, MeshSetModelLoader.Make( this, mesh, $"mount://{Ident}/{mesh}_part{part}.vmdl", only: part ) );
	}

	/// <summary>What is in memory of what has been loaded (mec_loaded).</summary>
	internal string Loaded => $"{modelShelf.Alive} models, {textureShelf.Alive} textures, {LiftedMaterials.Alive} lifted materials in memory";

	/// <summary>Adapter from the mount's read-only install filesystem to the readers' interface.</summary>
	sealed class MountFiles( BaseFileSystem fs ) : IGameFiles
	{
		public bool FileExists( string path ) => fs.FileExists( path );
		public Stream OpenRead( string path ) => fs.OpenRead( path );
	}
}
