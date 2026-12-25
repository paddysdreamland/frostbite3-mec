using System;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Mirror's Edge Catalyst, read straight from the player's own Steam install. Nothing is converted ahead of time and nothing from the
/// game ships with the mount. What every Frostbite game shares is <see cref="GameMount"/>'s; this is Catalyst's own: its enemies, Faith
/// and her footsteps, faces, voices, and what it does its own way (<see cref="CatalystProfile"/>).
/// </summary>
public class CatalystMount : GameMount
{
	/// <summary>The mount's ident, as in mount://mec/... and the project's Mounts/mec folder. Short like Facepunch's own (cs2, hlalyx, l4d2).</summary>
	public const string MountIdent = "mec";
	public override string Ident => MountIdent;
	public override string Title => "Mirror's Edge Catalyst";
	protected override long AppId => 1233570;
	protected override GameProfile Profile => CatalystProfile.Instance;
	protected override string LogName => "Catalyst";

	protected override ResourceLoader BlueprintPrefab( string name, BlueprintModelLoader model, string title ) =>
		CrowdPersonLoader.Handles( name ) ? new CrowdPersonLoader( name, model ) : base.BlueprintPrefab( name, model, title );
	protected override ResourceLoader LevelLoader( string level ) => new CatalystLevelLoader( level );
	protected override ResourceLoader Surface( PhysicsMaterial material ) => new SurfaceLoader( material ) { Flags = ResourceFlags.DeveloperOnly };
	protected internal override void ModelMade( Model model, RaycastSkin skin ) => CatalystFootsteps.Remember( model, skin );
	protected internal override FacePoses.Fitted FaceOn( string mesh, Skeleton skeleton ) => Faces.For( mesh )?.On( skeleton );
	protected internal override FaceTake IdleFace => Faces["Face_Idle"];
	protected internal override string OwnLightParameter => EchoLook.DamageName;
	protected internal override IReadOnlyDictionary<string, Vector4> CodeValues => PamGameSplineRenderEntity.CodeValues;
	protected internal override IReadOnlyList<string[]> ShaderPackTable => ShaderPacks.Table;
	static readonly string[] hourly = { "ToD_Windows", "ToD_EmissiveMultiplier" };   // of the shader parameters the game's clock drives, those its shaders read
	protected internal override IReadOnlyList<string> SceneShaderValues => hourly;

	protected override void MountGame( MountContext context )
	{
		// Its enemies, out of the spawn templates. So far those with a mind that has been tried.
		var enemies = new List<EnemyKind>(); var enemyModels = new Dictionary<string, EnemyModelLoader>( StringComparer.OrdinalIgnoreCase ); var size = new EnemySizeLoader { Flags = ResourceFlags.DeveloperOnly }; context.Add( ResourceType.Model, "enemies/size", size );
		foreach ( var (name, title) in new[] { ("aimelee_protector", "Protector"), ("aimelee_protector_nohelmet", "Protector (no helmet)"), ("aimelee_sentinel", "Sentinel"), ("aimelee_shockprotector", "Shock Protector"),
			("aimelee_subprotector", "Sub-Protector (cap and glasses)"), ("aimelee_subprotector_v02", "Sub-Protector (glasses)"), ("aimelee_subprotector_v03", "Sub-Protector (cap)"), ("aimelee_subprotector_v0_highhp", "Sub-Protector (cap, tougher)"),
			("aimelee_omnistatagent", "Omnistat Agent"), ("aimelee_echo_defaulthp", "Echo"), ("aimelee_echo_mediumhp", "Echo (two blows)"), ("aimelee_echo_lowhp", "Echo (one blow)"),
			("aimelee_protector_nobaton", "Protector (no baton)"), ("aimelee_protector_nohelmet_nobaton", "Protector (no helmet, no baton)"), ("aimelee_protectordummy", "Protector (training dummy)"),
			("airanged_enforcer01", "Enforcer"), ("airanged_enforcer02", "Enforcer (female)"), ("airanged_enforcerdistant", "Enforcer (distant)"), ("airanged_enforcer_lowsense", "Enforcer (short-sighted)"), ("airanged_enforcerdummy_lighthelmet_1hp", "Enforcer (training dummy)"), ("cutscene_enforcer_baton", "Enforcer (baton)") } )
		{
			string template = "characters/spawntemplates/enemy/spawntemplate_" + name; if ( !Frostbite.Ebx.ContainsKey( template ) || EnemyKind.Read( Frostbite, template ) is not { Body.Count: > 0 } k ) continue; enemies.Add( k ); string family = EnemyClips.Family( k.Type ), faces = k.Type.Contains( "SubProtector" ) ? "SubProtector" : name.Contains( "enforcer" ) ? "Enforcer" : null;
			EnemyModelLoader Body( string mesh, bool moves )
			{
				string path = $"enemies/{mesh[(mesh.LastIndexOf( '/' ) + 1)..]}{(moves ? "_" + family : "")}".ToLowerInvariant();
				if ( enemyModels.TryGetValue( path, out var known ) ) return known;
				return enemyModels[path] = new EnemyModelLoader( mesh, moves ? family : null, false, faces ) { Flags = ResourceFlags.DeveloperOnly };
			}
			// every part has to be known before anybody asks for the prefab
			for ( int i = 0; i < k.Body.Count; i++ ) Body( k.Body[i], i == 0 ); if ( k.Weapon is not null ) Body( k.Weapon, false );
			// an Echo's baton is one of light and has no parts to put it away with
			EnemyModelLoader closed = null; if ( k.Weapon?.EndsWith( "/cpf_baton_mesh", StringComparison.OrdinalIgnoreCase ) == true && !enemyModels.TryGetValue( "enemies/cpf_baton_closed", out closed ) ) enemyModels["enemies/cpf_baton_closed"] = closed = new EnemyModelLoader( k.Weapon, null, true ) { Flags = ResourceFlags.DeveloperOnly };
			context.Add( ResourceType.PrefabFile, $"enemies/{name}.prefab", new EnemyLoader( template, title, Body ) { Closed = closed, Size = size } );
		}
		foreach ( var (path, loader) in enemyModels ) context.Add( ResourceType.Model, path, loader );

		// Faith (stage A of the SWEP prototype): her body's parts, and the weapon that puts it on the player (CatalystFaith.cs).
		if ( Frostbite.Ebx.ContainsKey( FaithLoader.Customization ) )
		{
			var faithParts = new List<(string Mesh, FaithModelLoader Model)>();
			foreach ( var (mesh, _) in EnemyKind.Wears( Frostbite, FaithLoader.Customization ) )
			{
				var loader = new FaithModelLoader( mesh ) { Flags = ResourceFlags.DeveloperOnly };
				context.Add( ResourceType.Model, $"faith/{mesh[(mesh.LastIndexOf( '/' ) + 1)..]}".ToLowerInvariant(), loader ); faithParts.Add( (mesh, loader) );
			}
			// their spawn icons (user 2026-12-21): the right side of document 20 (Faith), the empty left side of document 14 (the player)
			const string faithPage = "ui/art/map/documents/document_20_faith", playerPage = "ui/art/map/documents/document_14_aline";
			var faithIcon = Frostbite.Ebx.ContainsKey( faithPage ) ? new SpawnIconLoader( faithPage, true ) { Flags = ResourceFlags.DeveloperOnly } : null;
			var playerIcon = Frostbite.Ebx.ContainsKey( playerPage ) ? new SpawnIconLoader( playerPage, false ) { Flags = ResourceFlags.DeveloperOnly } : null;
			if ( faithIcon is not null ) context.Add( ResourceType.Model, "faith/icon_faith", faithIcon );
			if ( playerIcon is not null ) context.Add( ResourceType.Model, "faith/icon_player", playerIcon );
			if ( faithParts.Count > 0 ) context.Add( ResourceType.PrefabFile, "faith/faith.prefab", new FaithLoader( faithParts, icon: faithIcon ) );
			// the same moves on the player's own s&box body (user 2026-12-21)
			if ( faithParts.Count > 0 ) context.Add( ResourceType.PrefabFile, "faith/faith_player.prefab", new FaithLoader( faithParts, player: true, icon: playerIcon ) );
		}

		// her footsteps, by the sound numbers of the material grid
		Footsteps = FaithFootsteps.Read( Frostbite );
		foreach ( var movement in new[] { "run", "walk", "land", "launch" } )
			for ( int sound = 0; sound < FootstepLoader.Table( Footsteps, movement ).Waves.Length; sound++ )
				if ( FootstepLoader.Table( Footsteps, movement ).Waves[sound] is not null )
					context.Add( ResourceType.GameResource, $"footsteps/{movement}_{sound}.sound", new FootstepLoader( movement, sound ) { Flags = ResourceFlags.DeveloperOnly } );

		toWarm = enemies;
	}

	List<EnemyKind> toWarm;

	/// <summary>The shaders the enemies wear, some eight of them, so that the first one does not have to wait for them.</summary>
	internal override void WarmUp()
	{
		if ( toWarm is not { } enemies || !IsMounted || Frostbite is not { } fs ) return; toWarm = null; var materials = Materials;
		async Task Find()
		{
			try
			{
				var wanted = await Background.Run( () =>
				{
					var all = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
					foreach ( var mesh in enemies.SelectMany( k => k.Body.Append( k.Weapon ).Concat( k.Worn.Select( w => w.Mesh ) ) ).Where( m => m is not null ).Distinct( StringComparer.OrdinalIgnoreCase ) )
						if ( fs.ReadEbx( mesh ) is { Root: not null } ebx ) for ( int i = 0; i < ebx.Root.List( "Materials" ).Count; i++ ) if ( materials.Resolve( ebx, i )?.ShaderName is { } shader ) all.Add( shader );
					return all;
				} );
				if ( Frostbite == fs ) FrostbiteShaders.Warm( wanted );
			}
			catch ( Exception ex ) { Log.Trace( $"Catalyst: {ex.Message}" ); }       // then they are asked for when they are needed
		}
		_ = Find();
	}

	protected override void ClearGame() { FootstepLoader.Clear(); EnemyClips.Clear(); CatalystHoles.Clear(); CatalystEffects.Clear(); }
	protected override void ShutdownGame() { Footsteps = null; }

	internal FaithFootsteps Footsteps { get; private set; }

	internal SoundEvent LoadFootstep( string movement, int sound ) => sound < FootstepLoader.Table( Footsteps, movement ).Waves.Length && FootstepLoader.Table( Footsteps, movement ).Waves[sound] is not null ? GameResource.Load<SoundEvent>( $"mount://{Ident}/footsteps/{movement}_{sound}.sound" ) : null;

	/// <summary>The faces of everybody who has one, read when the first of them is needed.</summary>
	public Faces Faces { get { lock ( facing ) return faces ??= new Faces( Frostbite ); } }
	Faces faces; readonly object facing = new();
	/// <summary>Which sound belongs to which mark in the enemies' animations.</summary>
	public CharacterSounds CharacterSounds { get { lock ( facing ) return characterSounds ??= new CharacterSounds( Frostbite ); } }
	/// <summary>What the enemies say, and when.</summary>
	internal VoiceRules VoiceRules { get { lock ( facing ) return voiceRules ??= new( Frostbite ); } }
	VoiceRules voiceRules;
	CharacterSounds characterSounds;
}
