using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith, stage A of the prototype (user, 2026-12-19: a SWEP that turns the player into Faith; map in C:\FrostbitePort\reference\faith_map).
// What is here: the weapon in Sandbox's spawn menu, her body put on the player while it is held, the camera at her CameraJoint.
// What is not here yet, because the game's code for it is still being traced (no guessing): how she moves. While stage A is held,
// the player moves as s&box moves them; her own walking, falling and everything after come with the drivers' code (stage B).

/// <summary>Her clips, read once from the city's animation package with her own rig and skeleton.</summary>
static class FaithClips
{
	/// <summary>Her skeleton (Characters/Skeletons/Skeleton_Faith).</summary>
	public static Skeleton SkeletonOf( CatalystMount host ) => host.Skeletons.All.First( s => s.Name.EndsWith( "/skeleton_faith", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// The standing pose: Faith.Stand's Idle Node plays NewLocoStandLayer, whose FaithStandPose_Chooser picks StandLookPhaseController (or its
	/// mirror), which holds Loco_Stand_360 at the phase FaithLoco.StandYawExpression. That value comes out of the LocomotionExpressionController's
	/// kernel (ComputePercentage over -pi..pi), so standing straight is the clip's middle (CatalystFaith.Mode.cs).
	/// </summary>
	public const string Stand = "Loco_Stand_360";

	/// <summary>The forward locomotion blend space's clips (Locomotion_Forward_SyncPoint_Blend_Space), slow to fast.</summary>
	public static readonly string[] Forward = { "Loco_WalkSlow_Fwd", "Loco_Walk_Fwd", "Loco_Jog_Fwd", "Loco_Sprint_Fwd" };
	/// <summary>Jumps and the fall: JumpStillSeq, JumpFastSeq/JumpSlowSeq/JumpVerySlowSeq (JumpFast3, then JumpFastLoop), JumpMediumSeq, FaithFallingLayer.</summary>
	public static readonly string[] Air = { "JumpStill", "JumpFast3", "JumpFastLoop", "JumpMedium", "Fall" };

	static readonly object gate = new();
	static List<MotionClip> clips;
	static readonly Dictionary<string, (float Length, float Speed)> sizes = new();

	/// <summary>A clip's length in seconds (0 if it is not one of hers).</summary>
	public static float Length( string name ) { lock ( gate ) { Measure(); return sizes.TryGetValue( name, out var z ) ? z.Length : 0; } }

	/// <summary>
	/// The forward clip whose own speed (its root's way over its length) is nearest hers. A stand-in for the 2D blend space (angle x speed),
	/// whose points are not decoded yet.
	/// </summary>
	public static string Nearest( float speed ) { lock ( gate ) { Measure(); return Forward.Where( sizes.ContainsKey ).OrderBy( n => MathF.Abs( sizes[n].Speed - speed ) ).FirstOrDefault(); } }

	/// <summary>Each clip's length and own speed (its root's way over its length), from the clips read; again if a code reload kept the clips but not this.</summary>
	static void Measure()
	{
		if ( sizes.Count > 0 || clips is null ) return;
		foreach ( var clip in clips ) { float len = (clip.Frames.Length - 1) / clip.FrameRate; sizes[clip.Name] = (len, len > 0 && clip.Way is { Length: > 1 } w ? (w[^1] - w[0]).Length() / len : 0); }
	}

	/// <summary>Whether her clips are read (a code reload can drop them while her models, built from them, stay cached).</summary>
	public static bool Read { get { lock ( gate ) return clips is not null; } }

	public static IReadOnlyList<MotionClip> Of( CatalystMount host )
	{
		lock ( gate )
		{
			if ( clips is not null ) return clips;
			var fs = host.Frostbite; var skeleton = SkeletonOf( host );
			var package = new AntPackage( fs.Read( fs.Res["animations/antanimations/levels/sp/sp_maincity/sp_maincity_win32_antstate"] ) );
			clips = new List<MotionClip>();
			foreach ( var name in new[] { Stand }.Concat( Forward ).Concat( Air ) )
				if ( MotionClip.Read( package, name, "Faith", skeleton ) is { } clip ) clips.Add( clip );
			sizes.Clear(); Measure();
			// her walking and falling drivers come out of the same package
			try { FaithDrivers.Read( fs, package ); } catch ( Exception e ) { Log.Warning( $"Faith: drivers not read: {e.Message}" ); }
			return clips;
		}
	}
}

/// <summary>One part of her body, with her clips.</summary>
public sealed class FaithModelLoader( string mesh ) : ResourceLoader<CatalystMount>
{
	protected override object Load() => MeshSetModelLoader.Make( Host, mesh, Path, FaithClips.Of( Host ), skeleton: FaithClips.SkeletonOf( Host ) );
}

/// <summary>The weapon that makes the player Faith, tagged "weapon" so that Sandbox lists it with the mounted weapons.</summary>
public sealed class FaithLoader : ResourceLoader<CatalystMount>
{
	/// <summary>Her look (PamCharacterCustomizationComponentData.GameViewCustomization of Characters/FaithCharacter).</summary>
	public const string Customization = "characters/Customizations/Faith/C_Faith_NoTattoo";
	readonly List<(string Mesh, FaithModelLoader Model)> parts; readonly bool player; readonly SpawnIconLoader icon;

	/// <param name="player">The Faith Controller (s&amp;box player): her moves on the player's own s&amp;box body (CatalystCitizenFaithController).</param>
	/// <param name="icon">The card its spawn icon is rendered from (CatalystSpawnIcon), or null for the render of the prefab itself.</param>
	public FaithLoader( List<(string Mesh, FaithModelLoader Model)> parts, bool player = false, SpawnIconLoader icon = null ) { this.parts = parts; this.player = player; this.icon = icon; Tags.Add( "weapon" ); }

	/// <summary>
	/// The meshes of her customization's first-person unlocks (VisualUnlockAsset.RenderIn1p: Unlock_Faith_Arms1p_NoTattoo, _UpperBody_NoTattoo_1p,
	/// _Lowerbody1p, _Toolbag1p). The same meshes are also there as third-person unlocks, with the head, head parts and hair.
	/// </summary>
	public static HashSet<string> FirstPerson( FrostbiteFileSystem fs )
	{
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var group in fs.ReadEbx( Customization )?.Root?.List( "VisualGroups" ).OfType<EbxObject>() ?? [] )
			foreach ( var unlock in group.List( "Visual" ) )
				if ( unlock is EbxPointer { Kind: EbxPointerKind.External } u && fs.EbxByGuid.TryGetValue( u.FileGuid, out var name ) && fs.ReadEbx( name ) is { Root: not null } e
					&& e.Root["RenderIn1p"] is true && EnemyKind.Garment( fs, e ) is { } part ) seen.Add( part.Mesh );
		return seen;
	}

	protected override async Task<object> LoadAsync()
	{
		var models = new List<(string Mesh, Model Model)>();
		foreach ( var (mesh, loader) in parts ) if ( await loader.GetOrCreate() is Model { IsError: false } m ) models.Add( (mesh, m) );
		if ( models.Count == 0 ) throw new InvalidOperationException( "Faith: no body" );
		Model card = null; try { card = icon is null ? null : await icon.GetOrCreate() as Model; } catch ( Exception e ) { Log.Warning( $"{Path}: no spawn icon ({e.Message})" ); }

		var builder = new PrefabBuilder().WithName( Path ).WithMetadata( "Title", player ? "Faith Controller (s&box player)" : "Faith Controller" ).WithMetadata( "Group", Host.Title ).WithMetadata( "PreviewModel", parts.First( p => p.Mesh.Contains( "/upperbody/" ) ).Model.Path );
		using ( builder.Scope() )
		{
			Game.ActiveScene.Enabled = false;
			var go = new GameObject( true, "Faith" ) { NetworkMode = NetworkMode.Object };
			CatalystFaithController swep = player ? go.AddComponent<CatalystCitizenFaithController>() : go.AddComponent<CatalystFaithController>();
			var body = new GameObject( go, false, "faith body" );
			SkinnedModelRenderer first = null; var all = new List<SkinnedModelRenderer>();
			// the upper body first: it is the one that is animated, and the others follow its bones
			foreach ( var (mesh, model) in models.OrderBy( p => p.Mesh.Contains( "/upperbody/" ) ? 0 : 1 ) )
			{
				var r = new GameObject( body, true, mesh[(mesh.LastIndexOf( '/' ) + 1)..] ).AddComponent<SkinnedModelRenderer>(); r.UseAnimGraph = false; r.Model = model;
				if ( first is null ) first = r; else r.BoneMergeTarget = first;
				all.Add( r );
			}
			first.Sequence.Name = FaithClips.Stand; first.Sequence.Blending = false; first.PlaybackRate = 0;
			swep.Body = body; swep.Animated = first; swep.Parts = all; swep.Meshes = models.OrderBy( p => p.Mesh.Contains( "/upperbody/" ) ? 0 : 1 ).Select( p => p.Mesh ).ToList();
			// her first-person set (RenderIn1p), drawn for her own eyes as an overlay (user 2026-12-20: in Catalyst the first-person body is an
			// overlay; the engine's handling of RenderIn1p is not traced); the third-person set then only casts her shadow, head included
			var firstPerson = player ? new HashSet<string>() : Host.Frostbite is { } fs1 ? FirstPerson( fs1 ) : new HashSet<string>();   // the player's body has its own
			foreach ( var (mesh, model) in models.Where( p => firstPerson.Contains( p.Mesh ) ) )
			{
				var r = new GameObject( body, true, mesh[(mesh.LastIndexOf( '/' ) + 1)..] + "_1p" ).AddComponent<SkinnedModelRenderer>(); r.UseAnimGraph = false; r.Model = model;
				r.BoneMergeTarget = first; r.RenderType = ModelRenderer.ShadowRenderType.Off; r.RenderOptions.Game = false; r.RenderOptions.Overlay = true;
				swep.View.Add( r ); swep.ViewMeshes.Add( mesh );
			}
			if ( card is { IsError: false } ) CatalystSpawnIcon.Add( go, card );
		}
		return builder.Create();
	}
}

/// <summary>
/// The Faith Controller (was the Faith SWEP; renamed 2026-12-21, user: a controller is what it is): a weapon slot that, while held, makes the player
/// wear her body, see through her eyes and move as she does. Her first-person parts (Unlock_*1p in her customization)
/// are the same meshes without head, hair and head parts; others see all of them.
/// </summary>
[Alias( "Catalyst.CatalystFaithController" )]
public class CatalystFaithController : BaseCombatWeapon
{
	/// <summary>Whether she is seen in her own body (false: the player's s&amp;box body wears her moves, CatalystCitizenFaithController).</summary>
	protected virtual bool OwnBody => true;

	[Property] public GameObject Body { get; set; }
	[Property] public SkinnedModelRenderer Animated { get; set; }
	[Property] public List<SkinnedModelRenderer> Parts { get; set; } = new();
	/// <summary>Each part's mesh, in the order of Parts: its colours come from her customization (the arms without tattoos).</summary>
	[Property] public List<string> Meshes { get; set; } = new();
	/// <summary>Her first-person set (her customization's RenderIn1p unlocks), seen by her own eyes only, as an overlay; and their meshes.</summary>
	[Property] public List<SkinnedModelRenderer> View { get; set; } = new();
	[Property] public List<string> ViewMeshes { get; set; } = new();

	bool dressed; RealTimeSince? dressing;



	/// <summary>Her parts in her colours, and their own materials as soon as their shaders are ready (as the enemies do, CatalystEnemy.Appears).</summary>
	void Dress()
	{
		if ( dressed || Application.IsHeadless || Directory.Get( CatalystMount.MountIdent ) is not CatalystMount { Frostbite: not null } host ) return;
		// from when she is first seen, not from when she was made: a slow first frame, or a while in the inventory, left her without colours and hair
		dressing ??= 0; bool first = dressing.Value < 0.1f;
		if ( first ) for ( int i = 0; i < Parts.Count && i < Meshes.Count; i++ ) if ( Parts[i].IsValid() ) CatalystAssets.Dress( Parts[i], FaithLoader.Customization, Meshes[i] );
		if ( first ) for ( int i = 0; i < View.Count && i < ViewMeshes.Count; i++ ) if ( View[i].IsValid() ) CatalystAssets.Dress( View[i], FaithLoader.Customization, ViewMeshes[i] );
		if ( first ) Clothe( host );
		bool all = true; foreach ( var r in Parts.Concat( View ) ) if ( r.IsValid() ) all &= LiftedMaterials.Settle( host, r );
		dressed = all || dressing.Value > 3;
	}

	bool clothed;

	/// <summary>
	/// Her hair (Unlock_Faith_Hair_3pCloth_InGame) is cloth: the mesh's ClothObjectBlueprint, held to her skeleton where her other meshes' skinning
	/// lies and moved by the solver as the lair characters' coats are (FrostbiteCharacterCloth). Its plain mesh stays off.
	/// </summary>
	void Clothe( CatalystMount host )
	{
		if ( clothed || !Body.IsValid() || !Animated.IsValid() || host.Frostbite is not { } fs ) return; clothed = true;
		var bones = FaithClips.SkeletonOf( host );
		foreach ( var mesh in Meshes )
		{
			if ( !mesh.EndsWith( "_mesh", StringComparison.OrdinalIgnoreCase ) || fs.EbxRootType.GetValueOrDefault( mesh[..^5] ) != "ClothObjectBlueprint" ) continue;
			string blueprint = mesh[..^5];
			try
			{
				if ( ClothData.Read( fs, blueprint ) is not { } data || ClothModel.Of( host.LoadModel( blueprint ) ) is not { } cloth ) { Log.Warning( $"Faith: {blueprint} has no cloth to move" ); continue; }
				var binding = ClothAnchors.Bind( fs, data, Meshes.Where( m => m != mesh ), bones );
				var go = new GameObject( Body, true, "hair cloth" ) { NetworkMode = NetworkMode.Never };
				var moves = go.AddComponent<FrostbiteCharacterCloth>( false ); (moves.Cloth, moves.Body, moves.Skeleton, moves.Mount, moves.Binding) = (cloth, Animated, bones, host, binding); moves.Enabled = true;
			}
			catch ( Exception e ) { Log.Warning( $"Faith: hair cloth not made: {e.Message}" ); }
		}
	}

	protected override void CreateViewModel() { }
	protected override void CreateWorldModel() { }

	// Not a gun (user 2026-12-20: it fired like a machine gun with endless ammo): no rounds, and the base's fire and its effects never run.
	// Her own attacks and dashes come from her input mappings and state flows (Faith's combat: mapped before it is built).
	protected override bool WantsPrimaryAttack() => false;
	protected override bool WantsSecondaryAttack() => false;
	public override void PrimaryAttack() { }
	public override void SecondaryAttack() { }

	protected override void OnEquipped()
	{
		UsesAmmo = false;
		base.OnEquipped();
		Wear();
	}

	/// <summary>
	/// Her own move mode on the player; it takes her body and camera (CatalystFaith.Mode.cs). Every machine puts its own on, so it is never
	/// networked: sent along with the player, or taken off by a refresh of the player, it would be another machine's.
	/// </summary>
	CatalystFaithMode Wear()
	{
		if ( !Body.IsValid() || Owner is not { } player ) return null;
		var mode = player.GameObject.GetOrAddComponent<CatalystFaithMode>(); mode.Flags |= ComponentFlags.NotNetworked | ComponentFlags.NotSaved; mode.Weapon = this; mode.Body = Body; mode.Animated = Animated; mode.Parts = Parts; mode.View = View; mode.WearsPlayer = !OwnBody; mode.Enabled = true;
		return worn = mode;
	}

	/// <summary>
	/// Her pose from her own machine to the others (CatalystFaith.Network.cs). Through the weapon, not her mode: the weapon is spawned over the
	/// network and has the same id everywhere, while each machine's mode has one of its own - messages to it reached nobody (2026-12-23).
	/// </summary>
	[Rpc.Broadcast( NetFlags.Unreliable | NetFlags.OwnerOnly )]
	internal void PoseSent( byte[] data )
	{
		if ( !IsProxy || !IsActive ) return;   // a late one after she was put away does not put her back on
		var mode = Owner?.GameObject.GetComponent<CatalystFaithMode>(); if ( !mode.IsValid() ) mode = Wear();
		mode?.PoseGot( data );
	}

	protected override void OnHolstered()
	{
		base.OnHolstered();
		Leave();
	}

	protected override void OnDestroy()
	{
		Leave();
		base.OnDestroy();
	}

	CatalystFaithMode worn;   // hers, on the player: once she is out of the inventory there is no owner left to ask for it (a joined player kept it, 2026-12-23)

	/// <summary>Her mode off the player, her body back in the weapon, put away.</summary>
	void Leave()
	{
		var mode = worn.IsValid() ? worn : Owner?.GameObject.GetComponent<CatalystFaithMode>(); worn = null;
		if ( mode.IsValid() && (!mode.Weapon.IsValid() || mode.Weapon == this) ) mode.Destroy();   // not the one another Faith has already put on
		if ( Body.IsValid() ) { Body.SetParent( GameObject, false ); Body.Enabled = false; }
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if ( OwnBody && Body.IsValid() && Body.Enabled ) Dress();
	}
}

/// <summary>
/// The Faith Controller (s&amp;box player) (user 2026-12-21): her moves, camera and rules as the Faith Controller's, worn by the player's own
/// s&amp;box body - the citizen's skeleton mapped onto hers (FaithRetarget). Her own body is still posed (her camera joint, hands and feet
/// come from it) but not drawn.
/// </summary>
[Alias( "Catalyst.CatalystCitizenFaithController" )]
public sealed class CatalystCitizenFaithController : CatalystFaithController
{
	protected override bool OwnBody => false;
}

/// <summary>
/// Faith's pose on the s&amp;box citizen's skeleton. Each mapped bone takes her bone's turn from its bind in her model, applied to the citizen's
/// bone after that bone's bind direction is turned onto hers (her bind and the citizen's differ: the citizen's upper arm hangs ~42 deg, an
/// A pose); bones it does not map (twists, helpers, face, IK targets) follow their parents as in the citizen's bind. Lengths are the
/// citizen's own; the pelvis goes where her hips are, scaled by the two hip heights. Model spaces of both: s&amp;box's (x ahead, y left, z up;
/// Bone.LocalTransform holds the bind in model space).
/// </summary>
sealed class FaithRetarget
{
	static readonly (string Faith, string Citizen)[] Pairs = Sides( ("Hips", "pelvis"), ("Spine", "spine_0"), ("Spine1", "spine_1"), ("Spine2", "spine_2"), ("Neck", "neck_0"), ("Head", "head") );
	static (string, string)[] Sides( params (string, string)[] middle )
	{
		var list = new List<(string, string)>( middle );
		foreach ( var (f, c) in new[] { ("Shoulder", "clavicle"), ("Arm", "arm_upper"), ("ForeArm", "arm_lower"), ("Hand", "hand"), ("UpLeg", "leg_upper"), ("Leg", "leg_lower"), ("Foot", "ankle"), ("ToeBase", "ball"),
			("HandThumb1", "finger_thumb_0"), ("HandThumb2", "finger_thumb_1"), ("HandThumb3", "finger_thumb_2"), ("HandIndex0", "finger_index_meta"), ("HandIndex1", "finger_index_0"), ("HandIndex2", "finger_index_1"), ("HandIndex3", "finger_index_2"),
			("HandMiddle0", "finger_middle_meta"), ("HandMiddle1", "finger_middle_0"), ("HandMiddle2", "finger_middle_1"), ("HandMiddle3", "finger_middle_2"), ("HandRing0", "finger_ring_meta"), ("HandRing1", "finger_ring_0"), ("HandRing2", "finger_ring_1"), ("HandRing3", "finger_ring_2"),
			("HandPinky0", "finger_pinky_meta"), ("HandPinky1", "finger_pinky_0"), ("HandPinky2", "finger_pinky_1"), ("HandPinky3", "finger_pinky_2") } )
		{ list.Add( ("Left" + f, c + "_L") ); list.Add( ("Right" + f, c + "_R") ); }
		return list.ToArray();
	}
	/// <summary>The bone each mapped bone points at (its direction in the bind), by the citizen's names.</summary>
	static readonly Dictionary<string, string> Aim = new()
	{
		["pelvis"] = "spine_0", ["spine_0"] = "spine_1", ["spine_1"] = "spine_2", ["spine_2"] = "neck_0", ["neck_0"] = "head",
		["clavicle_L"] = "arm_upper_L", ["arm_upper_L"] = "arm_lower_L", ["arm_lower_L"] = "hand_L", ["hand_L"] = "finger_middle_0_L", ["leg_upper_L"] = "leg_lower_L", ["leg_lower_L"] = "ankle_L", ["ankle_L"] = "ball_L",
		["clavicle_R"] = "arm_upper_R", ["arm_upper_R"] = "arm_lower_R", ["arm_lower_R"] = "hand_R", ["hand_R"] = "finger_middle_0_R", ["leg_upper_R"] = "leg_lower_R", ["leg_lower_R"] = "ankle_R", ["ankle_R"] = "ball_R",
		["finger_thumb_0_L"] = "finger_thumb_1_L", ["finger_thumb_1_L"] = "finger_thumb_2_L", ["finger_index_meta_L"] = "finger_index_0_L", ["finger_index_0_L"] = "finger_index_1_L", ["finger_index_1_L"] = "finger_index_2_L",
		["finger_middle_meta_L"] = "finger_middle_0_L", ["finger_middle_0_L"] = "finger_middle_1_L", ["finger_middle_1_L"] = "finger_middle_2_L", ["finger_ring_meta_L"] = "finger_ring_0_L", ["finger_ring_0_L"] = "finger_ring_1_L", ["finger_ring_1_L"] = "finger_ring_2_L",
		["finger_pinky_meta_L"] = "finger_pinky_0_L", ["finger_pinky_0_L"] = "finger_pinky_1_L", ["finger_pinky_1_L"] = "finger_pinky_2_L", ["finger_pinky_meta_R"] = "finger_pinky_0_R", ["finger_pinky_0_R"] = "finger_pinky_1_R", ["finger_pinky_1_R"] = "finger_pinky_2_R",
		["finger_thumb_0_R"] = "finger_thumb_1_R", ["finger_thumb_1_R"] = "finger_thumb_2_R", ["finger_index_meta_R"] = "finger_index_0_R", ["finger_index_0_R"] = "finger_index_1_R", ["finger_index_1_R"] = "finger_index_2_R",
		["finger_middle_meta_R"] = "finger_middle_0_R", ["finger_middle_0_R"] = "finger_middle_1_R", ["finger_middle_1_R"] = "finger_middle_2_R", ["finger_ring_meta_R"] = "finger_ring_0_R", ["finger_ring_0_R"] = "finger_ring_1_R", ["finger_ring_1_R"] = "finger_ring_2_R",
	};

	public Model Faith, Citizen;
	int[] order;              // the citizen's bones, parents first
	int[] parentOf;           // each citizen bone's parent (-1 at the root)
	int[] faithOf;            // the Faith bone (index in her model) a citizen bone takes its turn from, -1 none
	Rotation[] turn;          // per citizen bone: her bind turn inverted, the aim, the citizen's bind (her model turn x this = the citizen's)
	Transform[] restLocal;    // each citizen bone in its parent's bind
	float scale = 1; int pelvis = -1, hips = -1;
	Transform[] outModel; Rotation?[] rotOver;
	/// <summary>The hands put where hers are (two-bone IK; the mode sets it): the body others see where her hands hold something (hanging,
	/// ladders and pipes, vaults), the first-person copy always - her view's hands are hers. Sandbox's player (human.vmdl) is taller than her
	/// and its arms longer: unsolved, its hands swung to 0.18 m from her camera (hers 0.25 m; user 2026-12-21, "the retarget shoves the hands
	/// into the screen").</summary>
	public bool ArmsToHers;
	// the arms for the hand IK: the citizen's upper arm, forearm, hand and her forearm (the elbow, for the bend) and hand, left and right
	(int Upper, int Lower, int Hand, int HerElbow, int HerHand)[] arms = System.Array.Empty<(int, int, int, int, int)>();

	public static FaithRetarget Make( Model faith, Model citizen )
	{
		if ( faith is null || citizen is null ) return null;
		var r = new FaithRetarget { Faith = faith, Citizen = citizen };
		var bones = citizen.Bones.AllBones.ToArray(); int n = bones.Length;
		r.parentOf = new int[n]; r.faithOf = new int[n]; r.turn = new Rotation[n]; r.restLocal = new Transform[n]; r.outModel = new Transform[n];
		foreach ( var b in bones ) { r.parentOf[b.Index] = b.Parent?.Index ?? -1; r.faithOf[b.Index] = -1; }
		int Depth( int i ) { int d = 0; for ( int p = r.parentOf[i]; p >= 0 && d < 256; p = r.parentOf[p] ) d++; return d; }
		r.order = Enumerable.Range( 0, n ).OrderBy( Depth ).ToArray();
		foreach ( var b in bones ) r.restLocal[b.Index] = b.Parent is { } p ? p.LocalTransform.ToLocal( b.LocalTransform ) : b.LocalTransform;
		var faithIndex = Pairs.ToDictionary( p => p.Citizen, p => faith.Bones.GetBone( p.Faith ) );
		foreach ( var (fName, cName) in Pairs )
		{
			var cb = citizen.Bones.GetBone( cName ); var fb = faithIndex[cName]; if ( cb is null || fb is null ) continue;
			var align = Rotation.Identity;
			if ( Aim.TryGetValue( cName, out var aimC ) && citizen.Bones.GetBone( aimC ) is { } cAim && Pairs.FirstOrDefault( p => p.Citizen == aimC ).Faith is { } aimF && faith.Bones.GetBone( aimF ) is { } fAim )
			{
				var dC = cAim.LocalTransform.Position - cb.LocalTransform.Position; var dF = fAim.LocalTransform.Position - fb.LocalTransform.Position;
				if ( dC.Length > 1e-3f && dF.Length > 1e-3f ) align = FromTo( dC, dF );
			}
			r.faithOf[cb.Index] = fb.Index; r.turn[cb.Index] = fb.LocalTransform.Rotation.Inverse * align * cb.LocalTransform.Rotation;
		}
		r.rotOver = new Rotation?[n];

		r.arms = new[] { ("L", "Left"), ("R", "Right") }.Select( s => (citizen.Bones.GetBone( "arm_upper_" + s.Item1 ), citizen.Bones.GetBone( "arm_lower_" + s.Item1 ), citizen.Bones.GetBone( "hand_" + s.Item1 ), faith.Bones.GetBone( s.Item2 + "ForeArm" ), faith.Bones.GetBone( s.Item2 + "Hand" )) )
			.Where( a => a.Item1 is not null && a.Item2 is not null && a.Item3 is not null && a.Item4 is not null && a.Item5 is not null ).Select( a => (a.Item1.Index, a.Item2.Index, a.Item3.Index, a.Item4.Index, a.Item5.Index) ).ToArray();
		if ( citizen.Bones.GetBone( "pelvis" ) is { } pv && faith.Bones.GetBone( "Hips" ) is { } hp && hp.LocalTransform.Position.z > 1 )
		{ r.pelvis = pv.Index; r.hips = hp.Index; r.scale = pv.LocalTransform.Position.z / hp.LocalTransform.Position.z; }
		return r;
	}

	/// <summary>The rotation turning direction a onto direction b (the shortest).</summary>
	static Rotation FromTo( Vector3 a, Vector3 b )
	{
		a = a.Normal; b = b.Normal; float d = Vector3.Dot( a, b );
		if ( d < -0.9999f ) { var axis = MathF.Abs( a.x ) < 0.9f ? Vector3.Cross( a, Vector3.Forward ) : Vector3.Cross( a, Vector3.Left ); return Rotation.FromAxis( axis.Normal, 180 ); }
		var c = Vector3.Cross( a, b ); return new Rotation( c.x, c.y, c.z, 1 + d ).Normal;
	}

	/// <summary>
	/// The citizen's bones (in the citizen renderer's model space) for her pose `faithModel` (her bones in her renderer's model space): `into`
	/// = the citizen renderer's world transform made local, her renderer's world transform (the two bodies may stand differently).
	/// </summary>
	public Transform[] Pose( Transform[] faithModel, Transform faithWorld, Transform citizenWorld, Transform[] into = null )
	{
		System.Array.Clear( rotOver ); Solve( faithModel );
		// the hands where hers are (two-bone IK): the citizen's arms are not hers, and her hands are where her view expects them (user
		// 2026-12-21: the citizen's hands blocked the view while running; hanging they were 7-8 cm off the ledge)
		foreach ( var (u, l, h, herElbow, herHand) in ArmsToHers ? arms : System.Array.Empty<(int, int, int, int, int)>() )
		{
			if ( herHand >= faithModel.Length || herElbow >= faithModel.Length ) continue;
			var S = outModel[u].Position; var E0 = outModel[l].Position; var H0 = outModel[h].Position;
			float a = (E0 - S).Length, b = (H0 - E0).Length; if ( a < 1e-3f || b < 1e-3f ) continue;
			var toT = faithModel[herHand].Position - S; float d = toT.Length; if ( d < 1e-3f ) continue;
			var n = toT / d; d = Math.Clamp( d, MathF.Abs( a - b ) + 1e-3f, a + b - 1e-3f );
			// the bend: toward her elbow (else where the citizen's elbow is), across the shoulder-to-hand line
			var pole = faithModel[herElbow].Position - S; var pu = pole - n * Vector3.Dot( pole, n );
			if ( pu.Length < 1e-3f ) { pole = E0 - S; pu = pole - n * Vector3.Dot( pole, n ); } if ( pu.Length < 1e-3f ) continue; pu = pu.Normal;
			float x = (a * a - b * b + d * d) / (2 * d), y = MathF.Sqrt( MathF.Max( a * a - x * x, 0 ) );
			var E = S + n * x + pu * y; var T = S + n * d;
			var r1 = FromTo( E0 - S, E - S ); var r2 = FromTo( r1 * (H0 - E0), T - E );
			rotOver[u] = r1 * outModel[u].Rotation; rotOver[l] = r2 * r1 * outModel[l].Rotation;
		}
		if ( ArmsToHers && arms.Length > 0 ) Solve( faithModel );
		// from her renderer's model space into the citizen renderer's
		into ??= new Transform[outModel.Length];
		for ( int i = 0; i < outModel.Length; i++ ) into[i] = citizenWorld.ToLocal( faithWorld.ToWorld( outModel[i] ) );
		return into;
	}

	/// <summary>The citizen's bones in her model space, parents first: mapped ones turned as hers (or as the IK set them), placed on their parents.</summary>
	void Solve( Transform[] faithModel )
	{
		foreach ( int i in order )
		{
			int up = parentOf[i]; int f = faithOf[i];
			Rotation? turnTo = rotOver[i] ?? (f >= 0 && f < faithModel.Length ? faithModel[f].Rotation * turn[i] : null);
			if ( i == pelvis && hips >= 0 && hips < faithModel.Length )
				outModel[i] = new Transform( faithModel[hips].Position * scale, turnTo ?? restLocal[i].Rotation );
			else if ( up >= 0 )
			{
				var placed = outModel[up].ToWorld( restLocal[i] );
				outModel[i] = turnTo is { } tr ? placed.WithRotation( tr ) : placed;
			}
			else outModel[i] = restLocal[i];
		}
	}
}

