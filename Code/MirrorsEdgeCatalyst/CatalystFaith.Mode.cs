using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Movement;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith, stage B: her own move mode on the ordinary s&box player (user + me 2026-12-19). How she walks, sprints, jumps and falls is the
// game's walking and falling drivers (Frostbite/FaithDrivers.cs, traced from the code); what s&box does here is the translation: the
// player's body moves at the velocity the drivers give, s&box's collision stops and slides it, steps up 0.24 m (CollisionDriver's
// step-up) and keeps it on the floor while walking. Her body and camera are hers.
// The drivers run in the game's 60 Hz ticks (FAITH_MAP 5b), so the turn that slows her is counted per tick as in the game, whatever the
// frame rate. Her pose is the game's locomotion blend spaces (CatalystFaith.Pose.cs); the camera sits on her blended CameraJoint and looks
// where the mouse looks, with the game's vertical field of view (CameraRigFeature: FovIsHorizontal 0, FPSCameraData 59 degrees).
// Stand-ins, said plainly (GAPS.md): how her body turns after the mouse (PamplonaFeature steering mode 3) is traced but not decoded, so
// her body faces where she looks; landings, starts, stops and turns-in-place are not played; a jump that hits something starts a new arc.

/// <summary>Faith's way of moving, put on the player by the Faith weapon.</summary>
[Alias( "Catalyst.CatalystFaithMode" )]
public sealed partial class CatalystFaithMode : MoveMode
{
	const float Metre = MeshSetModelLoader.MetresToUnits;

	// ---- controls: the player's, or a test's (FaithTest drives her by script and records her) ----
	/// <summary>What she is told: held keys and the stick; pressed edges are worked out in the movement step.</summary>
	/// <remarks>
	/// Catalyst's default PC keys (user, 2026-12-20), which the game's own data agrees with: CharacterInputToConceptMap binds mouse 1 to
	/// ConceptMouseLeft, mouse 2 to ConceptMouseRight, Q to ConceptMouseMiddle, mouse 3 to ConceptFire and F to ConceptAltFire, and Faith's
	/// input matchers read the mouse as a button mask (1 left = Input.MoveEnemyAttackY, the heavy attack; 2 right = DashEnter / DashHold /
	/// Barge, Shift; 4 middle = Turn180, the quick turn). Light attack mouse 3 and Disruptor F are the user's (how the game routes concepts onto
	/// the keyboard keys its matchers name is not traced). Each is read from Sandbox's action on the same default key, so a rebind there
	/// carries over: Turn = SpawnMenu (Q), Light = ToolMenu (mouse 3), Heavy = attack1, Shift = attack2, Disrupt = Flashlight (F).
	/// </remarks>
	public struct Controls { public Vector3 Move; public bool Jump, Duck, Walk, Turn, Light, Heavy, Shift, Disrupt, Use; public Angles? Look; }
	/// <summary>A test's script (seconds since it began -> controls), or null for the player's own keys.</summary>
	public static Func<float, Controls> Script;
	public static float ScriptStart;
	/// <summary>A test's record: one line a movement step while set (at most 20,000).</summary>
	public static List<string> Recorded;
	Controls held, heldBefore;
	bool JumpPressed => Script is null ? Input.Pressed( "jump" ) : held.Jump && !heldBefore.Jump;
	bool DuckPressed => Script is null ? Input.Pressed( "duck" ) : held.Duck && !heldBefore.Duck;
	Controls Now() => Script is { } s ? s( Time.Now - ScriptStart ) : new Controls { Move = Input.AnalogMove, Jump = Input.Down( "jump" ), Duck = Input.Down( "duck" ), Walk = Input.Down( "run" ),
		// read in the fixed step's own input copy, which CatalystFaithKeys' clear of Q (start of the frame update) does not touch
		Turn = Input.Down( "spawnmenu" ), Light = Input.Down( "toolmenu" ), Heavy = Input.Down( "attack1" ), Shift = Input.Down( "attack2" ), Disrupt = Input.Down( "flashlight" ), Use = Input.Down( "use" ) };

	/// <summary>The controller she is worn through: her pose goes to the other players over it (CatalystFaithController.PoseSent).</summary>
	public CatalystFaithController Weapon { get; set; }
	public GameObject Body { get; set; }
	public SkinnedModelRenderer Animated { get; set; }
	public List<SkinnedModelRenderer> Parts { get; set; } = new();
	/// <summary>Her first-person set (her own eyes only), posed like the rest.</summary>
	public List<SkinnedModelRenderer> View { get; set; } = new();
	/// <summary>The player's own s&amp;box body wears her moves (CatalystCitizenFaithController): her body is posed but not drawn, and the
	/// citizen's skeleton takes her pose (FaithRetarget).</summary>
	public bool WearsPlayer { get; set; }
	SkinnedModelRenderer worn; bool wornGraph; FaithRetarget retarget;
	// the player's body for her own eyes in first person: a copy of it and its clothes, posed as it is, the head (and what hangs on it) shrunk
	// away - as her own first-person set has no head. s&box's controller keeps the body itself to its shadow there (HideBodyInFirstPerson).
	// Seen by this player only (NetworkMode.Never), depth-tested as her own set is
	GameObject wornViewRoot; SkinnedModelRenderer wornView; int wornViewParts = -1; bool[] headBone; Transform[] wornPose, wornViewPose;

	/// <summary>Her velocity in metres a second, s&amp;box axes.</summary>
	Vector3 velocity;
	/// <summary>How fast she goes, in units: the PlayerController's own Velocity stays zero under her.</summary>
	internal Vector3 Pace => velocity * Metre;
	FaithArc arc; bool airborne; float lastYaw = float.NaN;
	/// <summary>MovementSystem.CurrentMove: Locomotion 1, the jump sequences 2 (reset when they end), WallClimb 4, Wallrun 8 (reset on leave); the Fall node leaves it.</summary>
	int currentMove;
	/// <summary>Where the arc meant her to be after the last step (s&amp;box units), to see when something stopped her.</summary>
	Vector3? meant;
	SkinnedModelRenderer hidden; float radius, height; string duckButton;
	/// <summary>Where she was at the last step, and whether that step was the walking driver's.</summary>
	Vector3? lastPlace; bool wasWalking;
	/// <summary>Time not yet run by the drivers, and the turn not yet handed to a tick (radians).</summary>
	float ticksDue, turnDue;
	// ---- the pose ----
	enum Shows { Stand, Loco, Clip, Sequence, Air, Slide, Crouch, Wall, Vault, Hang, Dash, Rail, Slip, Corner, Bar, Zip }
	Shows shows = Shows.Stand; int node = -1; float sigX, sigY, cycle; string clip, then; float clipTime; bool clipLoops;
	FaithPoseSum pose, target, from; float fade = 1, fadeLength;
	Transform[] model; int[] boneOf; int camera = -1; Model boned;
	/// <summary>Each body part's bone numbers for her skeleton's bones (the parts are bone-merged; each is given the pose as well).</summary>
	readonly Dictionary<Model, int[]> partBones = new();
	const float Tick = 1f / 60;
	// ---- landings ----
	/// <summary>Character.JumpStartPosition's height (s&amp;box units), and Character.SkillRoll.InputCount: Ctrl taps while in the air.</summary>
	float jumpStartZ; int rollTaps;
	/// <summary>The sequence being played on her floor (a landing), its time in ticks, the driver its node adds, the yaw its clip's motion follows.</summary>
	FaithSequence seq; float seqTick; string seqNodeDriver; float seqYaw; bool seqHeavy; FaithArc rollArc;
	/// <summary>The sequence a SkillRoll(Fast) node plays (Land), and the Slide BoostOut node's (BeginBoostOut): their own ways out.</summary>
	FaithSequence rollSeq, boostSeq; string boostNote = "-";
	/// <summary>The CrouchJump node's sequence while it plays (in the air or on her floor): its own ways out only.</summary>
	FaithSequence crouchJumpOn;
	/// <summary>The node playing the sequence steers in mode 0 over all of it (CrouchToStand's PamplonaSteeringTag): her trajectory to the look.</summary>
	bool seqSteers;
	/// <summary>SlideToCrouch Node (CrouchSlideToCrouchSeq, CrouchWalkDriver): its tick while it plays, else -1.</summary>
	float slideToCrouchTick = -1;
	/// <summary>
	/// A missed attack (COMBAT_MAP 3e): its node (MeleeMissFlowAttack / MeleeMissMoveEnemy Node, null for none), its walking driver's setting and
	/// whether that driver reads the stick, the blends out of it (MoveOut, EndBranch), the integer game states (MeleeMiss_Integer_GameState),
	/// StandMirroredBool (the locomotion masters' BoolGameStateTags), the blend out of a sequence (-1: the landings' own).
	/// </summary>
	string missNode; FaithWalkSetting missWalk; bool missStick; float missOutMove, missOutEnd, seqOutBlend = -1; string missNote = "-";
	readonly Dictionary<string, int> intStates = new(); bool standMirrored;
	/// <summary>
	/// Faith's paired attacks (COMBAT_MAP 2a-2c): the target the attack search found this step (Disarm.HasAttackTarget), the pair being played,
	/// its enemy, and where the pair's space lies in the world (the anchor: a turn and a place) before and after the alignment.
	/// </summary>
	CatalystEnemy meleeTarget, pairEnemy; AntPair pair; float pairJoined, anchorYaw; Vector3 anchorAt; string pairNote = "-"; int lastWallSide = 4;
	/// <summary>An attack pressed during a pair (1 light, 2 heavy): the buffered branch-outs (ComboOut, MeleeHitOut) take it when they open.</summary>
	int pairQueued;
	bool LightPressed => held.Light && !heldBefore.Light;
	bool HeavyPressed => held.Heavy && !heldBefore.Heavy;
	/// <summary>
	/// When the movement last ran (s&amp;box runs it on the fixed physics step): the pose and camera are drawn every frame, so the sequence
	/// and slide clocks they show run on from there by the frame's time, at most one physics step ahead, instead of standing still between steps.
	/// </summary>
	float movedAt, moveStep = 1f / 50;
	float Shown( float tick ) => tick + Math.Clamp( Time.Now - movedAt, 0, moveStep ) * 60;
	/// <summary>Shown for a clock that runs at a rate (the inside corner's, at its blend's length): the part since the last step at that rate too
	/// (at 1 the fast turn's pose crept between steps and jumped at each: a flicker; user 2026-12-21).</summary>
	float Shown( float tick, float rate ) => tick + Math.Clamp( Time.Now - movedAt, 0, moveStep ) * 60 * rate;
	/// <summary>In the air: the jump's sequence (MovementSystem.JumpDatabase), or the Fall node's FallBlendSpace when she stepped off; their time in ticks.</summary>
	FaithSequence airSeq; float airTick, fallX;
	/// <summary>In the Fall node. It plays FallBlendSpace, or <see cref="fallSeq"/>, the row MovementSystem.FallDatabase has for the move she came from (off a zip line).</summary>
	bool falls { get => fallsNow; set { fallsNow = value; fallSeq = null; } }
	bool fallsNow; FaithSequence fallSeq;
	/// <summary>
	/// Movement.LandPrepareFloat (post-query kernel): towards 1 at 2 a second while in the air, falling, Ctrl held and the drop not deadly,
	/// else towards 0; it weighs the Fall node's RollPrepareSeq (RollPrepareLand: the body and camera already tipping into the roll), played
	/// from when it began. The Jump node plays it through RollPreparePhase, timed to the landing (PrepareRollPhase.TicksToLand): not decoded,
	/// so jumps use the Fall node's way as well.
	/// </summary>
	float landPrepare, prepareTick;
	/// <summary>PrepareRollPhase and PrepareRollPhase.TicksToLand (the Jump node's RollPreparePhase, post-query kernel).</summary>
	float preparePhase, prepareTicksToLand;
	/// <summary>
	/// The landing impulse (PamplonaPhysics, 0x142ef69c0): on touching down, strength = clamp((fall speed - MinFallSpeed 3) / MaxFallSpeed 12, 0, 1);
	/// then for LandingImpulseDuration 1 s it rises along a quarter cosine to its apex at 0.15 and falls along the game's ease-out table,
	/// times Character.Landing.Weight (InterpolateFloat to Character.Landing.TargetWeight, 1 while the Locomotion node is active: up in
	/// 0.05 s, down in 0.1 s). It weighs FaithMainLayer's LandAddBlendSpace, masked to the Camera dof: the camera dips.
	/// </summary>
	float landT = -1, landStrength, landWeight, landX, landImpactShown;
	/// <summary>Character.Weight.CameraAim now: 1 by default, a sequence's curve while it plays (the rolls take it to 0).</summary>
	float cameraAim = 1, aimLeaving = 1; bool aimFading;
	/// <summary>The frame the pose was last made in: the camera may ask for it before this component's update runs.</summary>
	float posedAt = -1;
	/// <summary>
	/// Her place at the last two movement steps (s&amp;box's fixed update, 50 a second) and their times: her body and eye are shown between them,
	/// so she moves smoothly at any frame rate (user 2026-12-21: the movement felt laggy). Off: shown where the last step left her.
	/// </summary>
	[Property] public bool SmoothMotion { get; set; } = true;
	Vector3 fixedPrev, fixedCur; float fixedPrevTime = -1, fixedCurTime = -1;
	/// <summary>Where she is shown now: between the last two steps by the time since the last one (a jump of more than 2 m, a teleport, is not
	/// smoothed; nor anything that moved her since the step, such as the engine's own interpolation).</summary>
	Vector3 ShownPosition()
	{
		// the controller can still ask a mode that has just been taken off her (a respawn) for its eye: its object is gone, and with it
		// WorldPosition (a NullReferenceException in every session since 2026-12-21); the last step's place stands in for that frame
		if ( !GameObject.IsValid() ) return fixedCur;
		if ( !SmoothMotion || fixedPrevTime < 0 || fixedCurTime <= fixedPrevTime || (WorldPosition - fixedCur).Length > 0.5f || (fixedCur - fixedPrev).Length > 2 * Metre ) { var last = WorldPosition; LayerShown( 1, ref last ); return last; }
		float a = Math.Clamp( (Time.Now - fixedCurTime) / (fixedCurTime - fixedPrevTime), 0, 1 );
		var place = Vector3.Lerp( fixedPrev, fixedCur, a ); LayerShown( a, ref place ); return place;
	}
	// ---- slide and crouch (CrouchConduit, Slide Start, Slide, SlideToCrouch, Crouch, CrouchWalk) ----
	enum Ducks { None, Slide, Crouch }
	Ducks ducks; float slideTick, uphill; Vector3 floorNormal = Vector3.Up;

	/// <summary>
	/// Off (the game): while she runs, SteadyCam keeps the run clips' camera sway out of the view. On: the sway is left in, the look of the
	/// early development videos (user, 2026-12-20).
	/// </summary>
	[ConVar( "mec_faith_early_sway", Saved = true, Help = "Leave the run animations' camera sway in Faith's view (Catalyst steadies it)" )] public static bool EarlySway { get; set; }

	public override int Score( PlayerController controller ) => 100000;
	/// <summary>The controller finds her floor and tells when she has none (MoveModeWalk allows both; a MoveMode does not by itself).</summary>
	public override bool AllowGrounding => false; // she finds her own floor (Floor) and moves herself (Kinematic)
	public override bool AllowFalling => false;

	public override void OnModeBegin()
	{
		if ( WearsPlayer )
		{
			// the player's body stays and is moved by her pose; her own parts are posed unseen (no game view, no shadow), her first-person set off
			if ( Controller.Renderer.IsValid() ) { worn = Controller.Renderer; wornGraph = worn.UseAnimGraph; worn.UseAnimGraph = false; }
			// (first person: s&box's own way - HideBodyInFirstPerson off - shows the legs only and shrinks the upper body, arms and head; user
			// 2026-12-21. So the controller keeps its own setting and she shows a copy without the head: WornView)
			foreach ( var r in Parts ) if ( r.IsValid() ) { r.RenderOptions.Game = false; r.RenderType = ModelRenderer.ShadowRenderType.Off; }
			foreach ( var r in View ) if ( r.IsValid() ) r.Enabled = false;
		}
		// (off already when we joined while she was worn: it came to us that way, and is hers to give back all the same)
		else if ( Controller.Renderer.IsValid() ) { hidden = Controller.Renderer; hidden.Enabled = false; }
		radius = Controller.BodyRadius; height = Controller.BodyHeight;
		// her capsule: 0.3 m round, 1.8 m tall (CapsuleCollisionComponentData 0.3 / 1.2 between the caps; CollisionDriver 0.3 / 1.8)
		Controller.BodyRadius = 0.3f * Metre; Controller.BodyHeight = 1.8f * Metre;
		// s&box's own ducking is not hers (held in the air it pulls the legs up, Half-Life's crouch jump): its input is switched off while she
		// is Faith, and her crouch and slide set the posture themselves (Duck below)
		duckButton = Controller.DuckButton; Controller.DuckButton = ""; Controller.UpdateDucking( false );
		if ( Body.IsValid() ) { Body.SetParent( GameObject, false ); Body.Enabled = true; }
		// her clips' lengths and speeds again after a code reload (one read of the animation package, off the main thread)
		if ( Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) is CatalystMount { Frostbite: not null } host )
		{
			if ( !FaithClips.Read ) _ = GameTask.RunInThreadAsync( () => FaithClips.Of( host ) );
			FaithPoses.Load( host ); // her blend spaces and their clips, once, off the main thread
		}
		Begin();
	}

	/// <summary>She stands where she is, in the middle of nothing.</summary>
	void Begin()
	{
		ticksDue = 0; turnDue = 0; shows = Shows.Stand; node = -1; fade = 1; lookPitch = float.NaN; low = false; ducks = Ducks.None; lastPlace = null; SwanReset(); coiled = false; coilArc = null;
		springboarding = false; dashing = Dashes.None; dashSeq = null; quickTurn = false; laActive = false; wallMove = WallMoves.None; wallLow = false; hangQt = false; hangQtEnter = 0; slip = Slips.None; slipSeq = null; slipSince = Time.Now; slipFrom = WorldPosition; slipIn = false; bodyUp = bodyUpFrom = upPrev = upCur = Vector3.Up; LayerReset(); rail = Rails.None; railLine = null; railSeq = null; railBlend = null; railSpace = null; railDriver = null; railSet = null; railFollow = null; around = null; zip = Zips.None; zipLine = null; bar = null; barLine = null; barLeft = null; barLeftTicks = 0; sbRecords.Clear(); sbVault = null; moveRing.Clear(); speedRing.Clear(); sbMoveWas = -1;
		hang = Hangs.None; hangSeq = null; vault = null; vaultHeave = false; wall = null; wallSeq = null; airSeq = null; falls = false; landPrepare = 0; seq = null; seqSteers = false; slideToCrouchTick = -1; currentMove = 0;
		velocity = Controller.Velocity / Metre; velocity.z = 0; airborne = false; arc = null; meant = null; // the floor rule decides on the first step
	}

	public override void OnModeEnd( MoveMode next )
	{
		SoundsStop();
		if ( hidden.IsValid() ) hidden.Enabled = true; hidden = null; OwnBodyBack();
		if ( worn.IsValid() ) { worn.UseAnimGraph = wornGraph; if ( worn.SceneModel is { } wm && wm.IsValid() ) wm.ClearBoneOverrides(); } worn = null; retarget = null;
		if ( wornViewRoot.IsValid() ) wornViewRoot.Destroy(); wornViewRoot = null; wornView = null; wornViewParts = -1;
		if ( Controller.IsValid() )
		{
			Controller.BodyRadius = radius; Controller.BodyHeight = height; Controller.DuckButton = duckButton ?? Controller.DuckButton; Controller.UpdateDucking( false );
			if ( feetWas == true && Controller.FeetCollider is { } feet && feet.IsValid() ) feet.Enabled = true; feetWas = null; // the controller sizes its capsule back itself
			if ( kinematicBody.IsValid() ) kinematicBody.MotionEnabled = true; kinematicBody = null;
		}
		foreach ( var r in Parts ) if ( r.IsValid() && r.SceneModel is { } pm && pm.IsValid() ) pm.ClearBoneOverrides();
		if ( Animated.IsValid() && Animated.SceneModel is { } m && m.IsValid() ) m.ClearBoneOverrides();
		if ( Body.IsValid() ) Body.Enabled = false;
	}

	protected override void OnDisabled() { if ( hidden.IsValid() ) hidden.Enabled = true; OwnBodyBack(); }

	/// <summary>What is drawn on the player's own body besides its base renderer: clothes, and the model a player-model add-on puts in its place.</summary>
	readonly HashSet<ModelRenderer> unseen = new();
	/// <summary>
	/// While her own body stands for the player's: nothing of the player's is drawn, on this machine only (the scene object's switch, which is never
	/// sent or saved). Every frame, since clothes and add-on models are made again whenever they change.
	/// </summary>
	void OwnBodyAway()
	{
		if ( Controller?.Renderer is not { } body || !body.IsValid() ) return;
		foreach ( var r in body.GameObject.Components.GetAll<ModelRenderer>( FindMode.EnabledInSelfAndDescendants ) )
			if ( r.SceneObject is { } so && so.IsValid() && so.RenderingEnabled ) { so.RenderingEnabled = false; unseen.Add( r ); }
	}
	void OwnBodyBack()
	{
		foreach ( var r in unseen ) if ( r.IsValid() && r.SceneObject is { } so && so.IsValid() ) so.RenderingEnabled = true;
		unseen.Clear();
	}

	public override void UpdateRigidBody( Rigidbody body )
	{
		body.Gravity = false; body.LinearDamping = 0; body.MotionEnabled = false; kinematicBody = body; // moved by her, kinematically
		// her collision is one capsule (CapsuleCollisionComponentData 0.3 m round; CollisionDriver 0.3 x 1.8 m, step-up 0.24): s&box's player is a
		// capsule over a box at the feet, whose square edge catches on small steps. While she is Faith the box is off and the capsule reaches the
		// floor; set here because the controller sizes its colliders each step (the hook it calls when it updates the body)
		if ( Controller.FeetCollider is { } feet && feet.IsValid() && feet.Enabled ) { feetWas ??= true; feet.Enabled = false; }
		if ( Controller.BodyCollider is { } capsule && capsule.IsValid() )
		{
			float r = Controller.BodyRadius, h = coiled ? CoilCapsule( r ) : low ? Controller.DuckedHeight : Controller.BodyHeight;
			capsule.Radius = r; capsule.Start = Vector3.Up * r; capsule.End = Vector3.Up * MathF.Max( r, h - r );
		}
	}
	bool? feetWas; Rigidbody kinematicBody;
	/// <summary>
	/// Her posture: crouched (the capsule as tall as s&amp;box's DuckedHeight, from the floor up). Kept by her, never through s&amp;box's ducking:
	/// UpdateDucking ducks as in the air - the feet come up 0.84 m - because the controller does not know she is on her floor (test course, 2026-12-19).
	/// </summary>
	bool low;

	/// <summary>Her own body is animated by her clips; the player's hidden s&amp;box body is left alone.</summary>
	public override void UpdateAnimator( SkinnedModelRenderer renderer ) { }

	/// <summary>
	/// MovementSystem.HasFloor (post-query kernel): a floor within 0.32 m under her. s&amp;box's controller does not ground a mode of its own
	/// (only MoveModeWalk does), so the floor is found here, by the game's own rule: no steeper than 45 degrees, unless she is stuck in a wedge.
	/// Returns how far down it is (s&amp;box units), or null.
	/// </summary>
	float? Floor()
	{
		// her capsule swept down (the game's collision is her capsule: on a step's edge the edge holds her up, where a ray from her middle
		// would find the lower floor and pull her off it - test course, 2026-12-19)
		var from = WorldPosition + Vector3.Up * 0.1f * Metre;
		var tr = Sweep( from, from + Vector3.Down * (0.1f + 0.32f) * Metre, true ).Run(); floorThing = null;
		LayerFloor( from, Vector3.Down * (0.1f + 0.32f) * Metre, ref tr );
		if ( !tr.Hit || tr.StartedSolid ) return null;
		float below = tr.Distance - 0.1f * Metre - Skin; // below it (a landing ends with her capsule on it) gives a little way up
		// which way it faces (Find Floor Processor(1) {66110800}, 0x142f47f30 / 0x142f47900, traced 2026-12-24): what her round bottom touches,
		// whose normal an edge tips, and a thin ray down her middle from 0.48 m up. The ray's is taken where it is walkable and at most 8 cm
		// deeper, or more upright and within 0.7 m: on stairs the tread's, not the edge's. (Several touched at once are averaged there: left out.)
		var on = tr; float contact = WorldPosition.z - below;
		var middle = Scene.Trace.Ray( WorldPosition + Vector3.Up * 0.48f * Metre, WorldPosition.WithZ( contact - 0.7f * Metre ) ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water", "npc" ).Run();
		if ( middle.Hit && !middle.StartedSolid )
		{
			float over = (middle.HitPosition.z - contact) / Metre - 0.02f;
			if ( over > -0.08f && middle.Normal.z > WalkableUp || middle.Normal.z > tr.Normal.z && MathF.Abs( over ) < 0.7f ) on = middle;
		}
		// steeper than 45 degrees (MinWalkableFloorY) is no floor, unless she is stuck in a wedge: her capsule, let down 0.6 m, gets no further than 0.1 m
		if ( on.Normal.z < WalkableUp )
		{
			var (note, hit) = (stepNote, lastHit); var at = WorldPosition + Vector3.Down * below; float sinks = Slide( at, Vector3.Down * 0.6f * Metre, false ).Distance( at ); (stepNote, lastHit) = (note, hit);
			if ( sinks > 0.1f * Metre ) return null;
		}
		floorNormal = on.Normal; floorThing = tr.GameObject; floorShape = tr.Collider; floorSlips = (TraversalFlags.Of( on ) & TraversalFlags.Stand) != 0;
		return below;
	}

	/// <summary>What <see cref="Floor"/> found last.</summary>
	GameObject floorThing; Collider floorShape;

	/// <summary>MinWalkableFloorY: how upright a floor's normal is at least.</summary>
	const float WalkableUp = 0.707f;

	public override void AddVelocity() { if ( Controller.Body.IsValid() ) Controller.Body.Velocity = Controller.WishVelocity; }

	// s&box to the drivers' axes (Y up) and back
	static System.Numerics.Vector3 F( Vector3 v ) => new( v.x, v.z, v.y );
	static Vector3 S( System.Numerics.Vector3 v ) => new( v.X, v.Z, v.Y );

	bool reported;
	public override Vector3 UpdateMove( Rotation eyes, Vector3 input )
	{
		if ( !IsValid || GameObject is null || Scene is null ) return Vector3.Zero; // the scene going away
		try
		{
			float dt = MathF.Max( Time.Delta, 1e-4f ); slipsOff = false; LayerBeforeStep(); Pushed();
			connectAge++; var wish = Move(); LayerWish( dt, ref wish ); Record( wish );
			// her CollisionDriver: her capsule moved kinematically with sweeps (s&box's body only follows), so no physics response pushes her
			// off a step's edge or slows her on it (test course, 2026-12-19)
			Kinematic( wish * dt ); LayerAfterMove(); upPrev = upCur; upCur = floorNormal;
			fixedPrev = fixedCur; fixedPrevTime = fixedCurTime; fixedCur = WorldPosition; fixedCurTime = Time.Now;
			return Vector3.Zero;
		}
		catch ( Exception e ) { if ( !reported ) { reported = true; Log.Warning( $"Faith: move failed: {e}" ); } return Vector3.Zero; }
	}

	Vector3 Move()
	{
		// nothing until the drivers are read and the weapon has handed her body over (it does so just after adding this mode)
		if ( !FaithDrivers.Ready || !Body.IsValid() || !Animated.IsValid() || Controller is null ) return Vector3.Zero;
		float dt = MathF.Max( Time.Delta, 1e-4f ); moveStep = Math.Clamp( Time.Now - movedAt, 1f / 240, 0.1f ); movedAt = Time.Now;
		heldBefore = held; held = Now(); if ( Script is not null && held.Look is { } scripted ) Controller.EyeAngles = scripted;
		// the walking driver keeps as its velocity what its collision let it move, (new - old) / dt (0x142f10f40): against a wall she stops
		if ( lastPlace is { } before && !airborne && wasWalking ) { var moved = (WorldPosition - before) / dt / Metre; velocity = velocity.WithX( moved.x ).WithY( moved.y ); }
		if ( lastPlace is { } was3 ) slipVelocity = (WorldPosition - was3) / dt / Metre;
		lastPlace = WorldPosition; wasWalking = false;
		Vector3? instead = null; LayerBeforeMove( dt, ref instead ); if ( instead is { } other ) return other;
		float yaw = Controller.EyeAngles.yaw; turnDue += float.IsNaN( lastYaw ) ? 0 : MathF.Abs( Wrap( yaw - lastYaw ) ) * MathF.PI / 180; lastYaw = yaw;
		var look = Rotation.FromYaw( yaw ); var ahead = look.Forward; var right = look.Right;
		// the stick: s&box's move input, x ahead and y to the left
		var move = held.Move; float magnitude = MathF.Min( new Vector2( move.x, move.y ).Length, 1 );
		float angle = FaithDrivers.StickAngle( move.x, -move.y );
		var stick = magnitude > 1.5e-5f ? (ahead * MathF.Sin( angle ) + right * MathF.Cos( angle )) * magnitude : Vector3.Zero;
		var here = WorldPosition;
		// Hang.QuickTurn.CanEnter.Timer (kernel a0350800, every update): 0.9 s from a Q press, counting down
		hangQtEnter = TurnPressed ? 0.9f : hangQtEnter - dt;
		AimSpring( dt ); if ( bar is null && zip == Zips.None ) barLeftTicks = MathF.Max( 0, barLeftTicks - dt * 60 );   // SplineSystem.CooldownTicks: while on no line
		
		if ( BeginDoor( here ) ) return velocity * Metre;   // a door (CatalystFaith.Doors.cs)
		if ( airborne )
		{
			slip = Slips.None; SlipKernel( here, null );
			if ( hang != Hangs.None ) return HangStep( here, dt ); // hanging from a ledge (CatalystFaith.Hang.cs)
			if ( rail != Rails.None ) return RailStep( here, dt ); // on a ladder or pipe (CatalystFaith.Rails.cs)
			if ( bar is not null ) return BarStep( here, dt ); // on a bar or a beam (CatalystFaith.Bars.cs)
			if ( zip != Zips.None ) return ZipStep( here, dt ); // on a zip line (CatalystFaith.Zipline.cs)
			if ( around is not null ) return CornerStep( here, dt ); // round a corner by its pole (CatalystFaith.CornerSwing.cs)
			if ( vault is not null ) return VaultStep( here, dt ); // vaulting: the Vault node's VaultDriver (CatalystFaith.Vault.cs)
			if ( wallMove != WallMoves.None ) return WallMoveStep( here, dt ); // the wall-climb's 180 turn or a shift (CatalystFaith.Walls.cs)
			if ( wall is not null ) return WallStep( here, dt ); // on a wall: the Wallrun / WallrunLow / WallClimb node and its driver (CatalystFaith.Walls.cs)
			if ( springboarding && arc is not null ) return SpringboardFly( here, dt ); // the Springboard node: collision off (CatalystFaith.Springboard.cs)
			if ( coiled && coilArc is not null && CoilStep( here, dt ) is { } coilV ) return coilV; // the Coil node (CatalystFaith.Springboard.cs); null: out of it this step
			if ( DuckPressed ) rollTaps++; // Character.SkillRoll.InputCount: rising edges of Input.SkillRollFast (Left Ctrl) in the air
			// an attack from the air: the attack search runs there too (Disarm.Enable: not with a deadly fall predicted - not built), the pair
			// comes from the enemy's tables by her situation (above: jump 3, running jump 6, from high 9); the pair's path brings her down
			if ( arc is not null && (LightPressed || HeavyPressed) )
			{
				var av = S( arc.Dir ) * arc.Speed + S( arc.Carry ) + Vector3.Up * (arc.Up + arc.Gravity * arc.Time); velocity = av;
				if ( MeleeTarget( here, true, MathF.Max( -av.z, 0 ) ) is { } airTarget )
				{
					meleeTarget = airTarget; int wasMove = currentMove;
					if ( BeginPair( LightPressed, here, null ) )
					{
						airborne = false; arc = null; meant = null; airSeq = null; falls = false; deathFall = 0; landPrepare = 0; prepareTick = 0; preparePhase = 0; prepareTicksToLand = 0;
						return velocity * Metre;
					}
					currentMove = wasMove;
				}
			}
			if ( arc is not null )
			{
				// LandConduit's entry: MovementSystem.HasFloor & !Character.InAir (post-query kernel). InAir = no floor, or more than 0.1 m above
				// it (0.3 when Floor.IsStuckInWedge - not traced, taken as false), or moving away from it (dot(Floor.Normal, velocity) > 0.001).
				// The walking driver then goes on with the arc's horizontal velocity.
				var arcVel = S( arc.Dir ) * arc.Speed + S( arc.Carry ) + Vector3.Up * (arc.Up + arc.Gravity * arc.Time);
				if ( Floor() is { } below && below <= 0.1f * Metre && Vector3.Dot( floorNormal, arcVel ) <= 0.001f )
				{
					float fallSpeed = -S( arc.At( arc.Time ) - arc.At( MathF.Max( 0, arc.Time - Tick ) ) ).z / Tick;
					landStrength = Math.Clamp( (fallSpeed - 3) / 12, 0, 1 ); landT = 0;
					var flat = arcVel.WithZ( 0 ); LayerLands( ref flat ); airborne = false; arc = null; meant = null; velocity = flat with { z = 0 }; ticksDue = 0; turnDue = 0;
					bool crouchJumpLands = airSeq is not null && ReferenceEquals( airSeq, crouchJumpOn ) && !falls; float crouchJumpTick = airTick;
					airSeq = null; falls = false; deathFall = 0; landPrepare = 0; prepareTick = 0; preparePhase = 0; prepareTicksToLand = 0;
					// the CrouchJump node has no landing of its own: its sequence plays on, on her floor, to its EndBranch (then the Crouch node)
					if ( crouchJumpLands ) { seq = crouchJumpOn; seqTick = crouchJumpTick; seqNodeDriver = null; seqYaw = Controller.EyeAngles.yaw; seqSteers = false; seqHeavy = false; rollArc = null; seqOutBlend = -1; missNode = null; pair = null; shows = Shows.Sequence; node = -1; }
					else Land( here, ahead, right, stick );
				}
			}
			if ( arc is not null )
			{
				// something stopped her where the arc meant her to be: a new arc from where she is (0x142f4bd80; horizontal part, see GAPS)
				if ( meant is { } m && here.Distance( m ) > 0.05f * Metre )
				{
					// the arc's own velocity slid along what it hit (0x142f0bae0 projects it off the hit normal); s&box does not hand over the
					// normal, so it is the way the collision pushed her: from where the arc meant her to where she is
					var push = lastHit is { } hit ? hit : (here - m).Normal; // what her sweep slid along (0x142f0bae0 projects off the hit normal)
					var was = S( arc.At( arc.Time ) - arc.At( MathF.Max( 0, arc.Time - dt ) ) ) / dt;
					var slid = was - push * Vector3.Dot( was, push );
					// (the part of it that belongs to the thing she left slides along as well, and stays apart: FaithArc.Carry)
					var with = S( arc.Carry ); with -= push * Vector3.Dot( with, push ); slid -= with.WithZ( 0 );
					var again = FaithArc.Begin( arc.Setting, F( here / Metre ), F( slid ), F( ahead ), FaithDrivers.Gravity );
					again.Up = slid.z; again.Speed = new Vector2( slid.x, slid.y ).Length; again.TakeOffDir = arc.TakeOffDir; again.Carry = F( with.WithZ( 0 ) ); arc = again;
				}
				// the obstacle analysis while she jumps or falls, and the ways onto a wall it opens
				var airV = S( arc.At( arc.Time ) - arc.At( MathF.Max( 0, arc.Time - dt ) ) ) / dt;
				// the Jump node's first way out: into Coil IF Input.CrouchHold in its JumpBranch window (the JumpFromSplineOrHang node's at any time)
				bool inCrouchJump = airSeq is not null && ReferenceEquals( airSeq, crouchJumpOn ) && !falls;
				if ( !inCrouchJump && airSeq is not null && !falls && (JumpsOff( airSeq ) || airSeq.Open( "JumpBranch", airTick )) && CoilWanted( airV.z ) && BeginCoil( here, airV, dt ) is { } coilIn ) return coilIn;
				// the FallToDeath node (ENTRY MovementSystem.DeathLandingHeight: more than 10 m under where she left the ground; read 2026-12-21):
				// the Fall node's first way out and the Jump node's (and JumpFromSplineOrHang's) after Coil, after their first update, blend 16
				// ticks. It plays FallToDeathBlendspace over Character.MovingAngle (FallToDeathLeft / Fwd / RightSeq at -1.5 / 0 / 1.5, 150 ticks,
				// their FallingDriver the whole way), at its end FallToDeathLoop (FallToDeathFwdLoopSeq, looping; blend 20); out only by landing
				// (LandConduit: the death row) - SoftlandingFall not built. The HangDrop node goes to the Fall node first.
				if ( deathFall == 0 && airTick > 0 && (falls || (airSeq is not null && airSeq.Name is not ("HangEndSeq" or "HangFreeEndSeq"))) && (jumpStartZ - here.z) / Metre > 10 )
				{
					deathFall = 1; deathTick = 0; airSeq = null; falls = false; Change( 16 );
					if ( FaithDrivers.Falls.GetValueOrDefault( "FallingDriver" ) is { } fd )
					{
						var own = airV - S( arc.Carry );
						var again = FaithArc.Begin( fd, F( here / Metre ), F( own ), F( ahead ), FaithDrivers.Gravity );
						again.Up = own.z; again.Speed = new Vector2( own.x, own.y ).Length; again.TakeOffDir = arc.TakeOffDir; again.Carry = arc.Carry; arc = again;
					}
				}
				if ( deathFall > 0 )
				{
					arc.Steer( F( stick ), F( here / Metre ), dt ); arc.Time += dt * arc.TimeScale;
					var toD = S( arc.At( arc.Time ) ) * Metre; meant = toD; return (toD - here) / dt;
				}
				AnalyzeForVault( here, airV, magnitude, angle );
				// the Fall node into Jump IF Input.Jump & MovementSystem.HasJumpLedge in its LateJump window (second in its order, after
				// FallToDeath): the late jump, helped from the edge she ran off (CatalystFaith.JumpAssist.cs)
				if ( JumpPressed && obstacle.Type == ObstacleAssistLedge && LateJumpOpen() && LateJump( here, ahead, right, airV, dt ) is { } late ) return late;
				if ( airSeq?.Name is "HangEndSeq" or "HangFreeEndSeq" )
				{
					// the HangDrop node (read 2026-12-21): its only ways out are the Fall node at the drop sequence's EndBranch (HangEndSeq 20..28,
					// HangFreeEndSeq 15..24) and LandConduit (above); in the Fall node the falling grab (Hang IF HasLedge) can catch a ledge below
					if ( airSeq.Open( "EndBranch", airTick ) || airTick >= airSeq.Ticks ) { airSeq = null; falls = true; airTick = 0; }
				}
				else if ( falls )
				{
					// the Fall node's ways, in its order (read 2026-12-21; soft landing, JumpTurn180, MAG rope and glass not built):
					// Hang (HasLedge & !CrouchHold), [LandConduit: above], Jump IF Input.Jump & Wallrun.LateJumpAllowed, WallrunLow IF Input.Jump in
					// LowWallrun (its entry IsLowWallrunAllowed & Input.Moving), Vault, Springboard, Wallrun (after its first update)
					// before the ledge, a bar ahead (not a mere beam) while Ctrl is up, or a beam at her feet (CatalystFaith.Bars.cs)
					if ( IntoBar( here, airV, dt, "fall", !held.Duck, true, hangs: true ) is { } onBarF ) return onBarF;
					if ( HangEntry( here, airV ) && BeginHang( here, airV, false ) ) return HangStep( here, dt );
					if ( RailFromAir( here, airV ) is { } onRail ) return onRail; // the Fall node's ladders and pipes (CatalystFaith.Rails.cs)
					if ( IntoZip( here, airV, dt, "fall" ) is { } onZipF ) return onZipF; // a zip line ahead (CatalystFaith.Zipline.cs)
					if ( JumpPressed && LateWallJumpAllowed && LateJump( here, ahead, right, airV, dt, currentMove, "late wall jump" ) is { } lateWall ) return lateWall;
					if ( JumpPressed && LowWallrunOpen() && magnitude > 1.5e-5f && LowWallrunAllowed( airV.z ) ) { wallObstacle = obstacle; return BeginWall( false, here, airV, dt, low: true ); }
					if ( VaultEntry( here, airV.z, new Vector2( airV.x, airV.y ).Length ) && BeginVault( here, airV ) ) return VaultStep( here, dt );
					if ( held.Jump && SpringboardAllowed( here ) && BeginSpringboard( here, dt ) is { } sprungF ) return sprungF;
					if ( IntoWall( here, airV, magnitude, angle, dt ) is { } onWallF ) return onWallF;
				}
				else if ( inCrouchJump )
				{
					// the CrouchJump node's only way out in the air: the Fall node IF !MovementSystem.HasFloor in its FallOut window (BlendCurve 24)
					if ( airSeq.Open( "FallOut", airTick ) ) { airSeq = null; crouchJumpOn = null; falls = true; airTick = 0; Change( 24 ); }
				}
				else
				{
					// the Jump node's: Vault IF Movement.IsInJumpState (the whole jump), Pipe / Ladder ahead (facing it, !Input.CrouchHold; any time), Hang
					// in JumpBranch, WallClimb and Wallrun in JumpBranch, Springboard in JumpBranch on Space held (CatalystFaith.Springboard.cs). The
					// JumpFromSplineOrHang node (its JumpOffSeq rows): Hang in JumpBranch, then Ladder / Pipe ahead (facing it) in JumpBranch
					bool offHang = JumpsOff( airSeq ), jumpBranch = airSeq is null || airSeq.Open( "JumpBranch", airTick );
					if ( !offHang && VaultEntry( here, airV.z, new Vector2( airV.x, airV.y ).Length ) && BeginVault( here, airV ) ) return VaultStep( here, dt );
					if ( !offHang && !held.Duck && RailAhead( here, airV, "jump" ) is { } onRailJ ) return onRailJ;
					if ( jumpBranch && HangEntry( here, airV ) && BeginHang( here, airV, airSeq is not null ) ) return HangStep( here, dt );
					if ( offHang && jumpBranch && RailAhead( here, airV, "jump from spline or hang" ) is { } onRailH ) return onRailH;
					// then a bar ahead or a beam at her feet, and only then a vault, all in JumpBranch; the Jump node's bars come after its walls
					if ( offHang && jumpBranch && IntoBar( here, airV, dt, "jump from spline or hang", true, true ) is { } onBarH ) return onBarH;
					if ( offHang && jumpBranch && VaultEntry( here, airV.z, new Vector2( airV.x, airV.y ).Length ) && BeginVault( here, airV ) ) return VaultStep( here, dt );
					if ( IntoWall( here, airV, magnitude, angle, dt ) is { } onWall ) return onWall;
					if ( !offHang && jumpBranch && IntoBar( here, airV, dt, "jump", true, true ) is { } onBarJ ) return onBarJ;
					if ( jumpBranch && IntoZip( here, airV, dt, offHang ? "jump from spline or hang" : "jump" ) is { } onZip ) return onZip; // both have the zip line after those
					if ( held.Jump && SpringboardAllowed( here ) && (airSeq is null || airSeq.Open( "JumpBranch", airTick )) && BeginSpringboard( here, dt ) is { } sprung ) return sprung;
				}
				arc.Steer( F( stick ), F( here / Metre ), dt );
				arc.Time += dt * arc.TimeScale;   // the jump assist's clock (0x142f4d790); 1 otherwise
				var to = S( arc.At( arc.Time ) ) * Metre; meant = to;
				var v = (to - here) / dt;
				return v;
			}
		}

		if ( !airborne )
		{
			var floor = Floor(); SlipKernel( here, floor );
			// the quick turn (Faith.ArmsAndHands, a layer over this flow): Q pressed (CatalystFaith.Springboard.cs)
			QuickTurnStep( floor, dt );
			// down a slope without a say in it (CatalystFaith.UncontrolledSlide.cs); null: out of it, into what follows below
			if ( slip != Slips.None && SlipStep( here, ahead, right, move, floor, dt ) is { } slipV ) return slipV;
			// a dash node (Shift, CatalystFaith.Springboard.cs): its ways out, then its driver; null: out into Locomotion or Fall, which go on below
			if ( dashing != Dashes.None && DashStep( here, ahead, right, stick, magnitude, floor, dt ) is { } dashV ) return dashV;
			// her posture, every step from her own state (s&box does not stand up in the air, which left it ducked): crouched while she crouches
			// or slides, or while a sequence's collision driver collides crouched (the rolls), else standing if there is room
			bool wantLow = ducks != Ducks.None || (seq is not null && (seq.DriverAt( seqTick ) ?? seqNodeDriver)?.EndsWith( "|crouch" ) == true);
			if ( wantLow != low && (wantLow || CanStand()) ) low = wantLow;
			// a landing's sequence: its exits first (JumpBranch, FallOut, MoveOut, EndBranch), then its driver moves her
			// a pair's half plays in __Faith.Master (the DisarmAndAttack Slave Node): no floor rule takes her out of it, only its own ways out
			// the SkillRoll / SkillRollFast nodes have no way out on losing the floor but Fall IF !MovementSystem.HasFloor in their MoveOut
			// window (anim_faith_flows 741 / 752): off an edge the roll plays on, its FallingDriver (TagEnable Character.Falling) carrying her
			bool rollOn = floor is null && seq is not null && ReferenceEquals( seq, rollSeq ) && !seq.Open( "MoveOut", seqTick ) && seqTick < seq.Ticks;
			// a CollisionDriver's clip that lifts her (the still crouch jump's hop): off her floor while its trajectory is up, no fall (no FallOut there)
			bool lifted = seq is not null && floor is null && !airborne && seq.DriverAt( seqTick )?.Contains( "CollisionDriverAsset" ) == true && SeqRise( seqTick ) > 0.02f;
			bool inSequence = seq is not null && (floor is not null || pair is not null || rollOn || lifted) && !(JumpPressed && !rollOn && !ReferenceEquals( seq, crouchJumpOn ) && (seq.Open( "JumpBranch", seqTick ) || ReferenceEquals( seq, rollSeq ) && seq.Open( "MoveOut", seqTick )));   // the SkillRoll nodes jump in their MoveOut
			if ( seq is not null && inSequence )
			{
				seqTick += dt * 60;
				bool moving = magnitude > 1.5e-5f;
				// CrouchToStand Node -> Crouch Node IF Input.CrouchHold
				if ( seq.Name == "CrouchToStandSeq" && held.Duck ) { seq = null; seqSteers = false; inSequence = false; ducks = Ducks.Crouch; low = true; slideToCrouchTick = -1; seqOutBlend = 10; }   // the pose code goes into the crouch (StartNode 4)
				// Slide BoostOut Node (no MoveOut): CrouchWalk / StandToCrouch IF Input.CrouchHold in CrouchOut (BlendCurve 22 / AccelBlend 16), Locomotion
				// IF !Input.ForwardTrueBackFalse (keyboard: none of W, A, D held) in StandOut (AccelBlend 16), Locomotion at EndBranch (AccelBlend 16)
				bool boost = seq is not null && ReferenceEquals( seq, boostSeq );
				if ( boost && held.Duck && seq.Open( "CrouchOut", seqTick ) ) { bool walks = held.Move.Length > 0.01f; seq = null; seqSteers = false; inSequence = false; ducks = Ducks.Crouch; low = true; slideToCrouchTick = -1; seqOutBlend = walks ? 22 : 16; boost = false; boostNote += " > crouch"; }
				else if ( boost && !(held.Move.x > 0.5f || MathF.Abs( held.Move.y ) > 0.5f) && seq.Open( "StandOut", seqTick ) ) { seqOutBlend = 16; seq = null; inSequence = false; boost = false; boostNote += " > stand"; }
				bool movedOut = seq is not null && moving && !boost && seq.Open( "MoveOut", seqTick );
				// EndBranch is a point in most sequences (EndLinkOffset 0: CrouchJumpStillSeq at 63 of 66): open on the step that crosses it (2026-12-22:
				// only an exact tick opened it, so every one played to its end - the still crouch jump into its clip's next hop, feet 0.24 m in the floor)
				if ( seq is not null && (seqTick >= seq.Ticks || seq.Open( "EndBranch", seqTick ) || seq.Crossed( "EndBranch", seqTick - dt * 60, seqTick ) || movedOut) )
				{
					if ( boost ) { seqOutBlend = 16; boostNote += " > end"; }
					bool crouchJumpEnds = ReferenceEquals( seq, crouchJumpOn );
					// a missed attack's node into Locomotion: IF Input.Moving in MoveOut (OverrideBlend d52a0800, 16 ticks) or in EndBranch (the
					// MoveEnemy node's BlendCurve 00710800, 32; the FlowAttack node's has none: the EndBranch window's own blend, which of the two
					// a transition takes when both are there is not traced)
					if ( missNode is not null ) { seqOutBlend = movedOut ? missOutMove : missOutEnd >= 0 ? missOutEnd : seq.EndBlend; missNode = null; }
					pair = null; pairEnemy = null; pairDoor = null;
					seq = null; inSequence = false;
					// the CrouchJump node at its EndBranch: the Crouch node (BezierBlend 24); LandConduit after it is never reached on her floor
					if ( crouchJumpEnds ) { crouchJumpOn = null; ducks = Ducks.Crouch; low = true; slideToCrouchTick = -1; seqOutBlend = 24; }   // the pose code goes into the crouch (StartNode 4)
				}
				// a missed attack's node into itself or the other: in its MoveOut window, the other attack button (its entry conditions: below)
				else if ( missNode is not null && seq.Open( "MoveOut", seqTick ) && (LightPressed || HeavyPressed) && BeginMiss( LightPressed, here, ahead, right, floor ) ) { }
				// into UncontrolledSlideStart (its ENTRY UncontrollableSlide.Enter): the rolls' nodes in their SlideOut window, the missed attacks' at any time
				if ( seq is not null && SlipEnter && (missNode is not null || ReferenceEquals( seq, rollSeq ) && seq.Open( "SlideOut", seqTick )) )
				{ BeginSlip( Slips.Start, 8 ); return SlipDrive( here, move, floor ?? 0, dt ); }
			}
			else { if ( seq is not null && missNode is not null ) missNode = null; if ( seq is not null ) { pair = null; pairEnemy = null; pairDoor = null; } seq = null; }
			if ( inSequence )
			{
				string driver = seq.DriverAt( seqTick ) ?? seqNodeDriver;
				// a missed attack's WalkingDriver (MeleeMissWalkingDriver: no stick, WalkSetting.MeleeMiss; MeleeMissRunningWalkingDriver: the stick,
				// WalkSetting.MeleeMissRunning): she walks on by its setting, the Locomotion node's ways out (jump, crouch, dash) not hers
				if ( pair is not null )
				{
					if ( LightPressed ) pairQueued = 1; else if ( HeavyPressed ) pairQueued = 2;
					// the DisarmAndAttack Slave Node into itself: ComboOut / ComboTransitionOut (in at ComboIn), MeleeHitOut (in at TicksToTargetIn)
					if ( pairQueued != 0 && pairEnemy.IsValid() && pairEnemy.Attackable && (seq.Open( "ComboOut", seqTick ) || seq.Open( "ComboTransitionOut", seqTick ) || seq.Open( "MeleeHitOut", seqTick )) )
					{
						meleeTarget = pairEnemy; bool chained = BeginPair( pairQueued == 1, here, floor, true ); pairQueued = 0;
						if ( chained ) return velocity * Metre + Vector3.Down * (floor ?? 0) / dt;
					}
					if ( PairStep( here, ahead, right, stick, magnitude, angle, floor, driver, dt ) is { } paired ) return paired;
				}
				if ( missNode is not null && driver is not null && driver.StartsWith( "WalkingDriverAsset" ) )
				{
					bool withStick = driver.EndsWith( ":MeleeMissRunningWalkingDriver" ); var ms = withStick ? FaithDrivers.MeleeMissRunning : FaithDrivers.MeleeMiss;
					if ( ms is not null )
					{
						velocity = WalkTicks( ms, ahead, right, withStick ? stick : Vector3.Zero, withStick ? magnitude : 0, withStick ? angle : 0, dt );
						return velocity * Metre + Vector3.Down * (floor ?? 0) / dt;
					}
				}
				if ( driver is null || !driver.StartsWith( "WalkingDriverAsset" ) )
				{
					// a roll: the FallingDriver's arc, flat (on her floor the collision holds her up); a CollisionDriver: the clip's own motion moves her
					// (its way along the yaw she had when it began), collision as s&box has it
					// steering mode 0 (PamplonaSteeringTag; look update 0x142f2c410): her trajectory turns to the look yaw - the full angle each tick,
					// no rate in that update - and the clip's own motion goes along it: the rolls' AnimationCrouchCollisionDriver runs the whole node,
					// their FallingDriver only while Character.Falling (read 2026-12-21; user: the roll could not be steered, locked to the animation)
					if ( seqSteers || seq.Steering.Any( w => seqTick >= w.From && seqTick <= w.To && w.What == "0" ) ) seqYaw = Controller.EyeAngles.yaw;
					if ( rollOn && FaithDrivers.Falls.GetValueOrDefault( "FallingDriver" ) is { } rollFall )
					{
						// Character.Falling: the FallingDriver's arc from where she left the floor (no height, her own speed) moves her; the roll's clip plays on.
						// Ours: which of the node's two drivers moves her while both are on (the clip's own motion is left out in the air)
						rollArc ??= FaithArc.Begin( rollFall, F( here / Metre ), F( velocity ), F( ahead ), FaithDrivers.Gravity );
						rollArc.Time += dt * rollArc.TimeScale; var rollTo = S( rollArc.At( rollArc.Time ) ) * Metre;
						velocity = (rollTo - here) / dt / Metre; return (rollTo - here) / dt;
					}
					rollArc = null;
					velocity = SequenceMotion( dt );
					// a CollisionDriver moves her by the clip's trajectory, its height too (MotionClip.Lift): CrouchJumpStillSeq's AnimationCrouchCollision-
					// Driver lifts her 0.49 m and sets her down by tick 54 (2026-12-22: kept on the floor, her feet went 0.2 m into it). Off the floor while
					// the trajectory is up; her floor holds her again once it is down
					if ( driver is not null && driver.Contains( "CollisionDriverAsset" ) )
					{
						float r1 = SeqRise( seqTick ), r0 = SeqRise( MathF.Max( 0, seqTick - dt * 60 ) ), dz = r1 - r0;
						if ( MathF.Abs( dz ) > 0.5f ) dz = 0;   // a cut's change, not motion
						// to the clip's height over where the lift began, not step by step (frame by frame the controller's own fall in between added up:
						// 0.17 m low by the end of the hop's way down)
						if ( r1 > 0.02f || r0 > 0.02f )
						{
							if ( !ReferenceEquals( liftFor, seq ) ) { liftFor = seq; liftBase = here.z - r0 * Metre; }
							Controller.PreventGrounding( 0.1f ); return velocity * Metre + Vector3.Up * (liftBase + r1 * Metre - here.z) / dt;
						}
						liftFor = null;
					}
					return velocity * Metre + Vector3.Down * (floor ?? 0) / dt;
				}
				// a WalkingDriver: she walks on as on her floor (below), by that driver's own settings; steering mode 0 turns her with the look, as walking
				if ( seq.Steering.Any( w => seqTick >= w.From && seqTick <= w.To && w.What == "0" ) ) seqYaw = Controller.EyeAngles.yaw;
			}
			// a beam at her feet: the Locomotion node's (while she moves) and the slides' (CatalystFaith.Bars.cs), before the ladders and pipes
			if ( seq is null && (ducks == Ducks.None && velocity.WithZ( 0 ).Length > 0.1f || ducks == Ducks.Slide || slideToCrouchTick >= 0) && IntoBar( here, velocity.WithZ( 0 ), dt, ducks == Ducks.None ? "locomotion" : "slide", false, true ) is { } onBeam ) return onBeam;
			// the Locomotion node's ladders and pipes (CatalystFaith.Rails.cs)
			// (none of the nodes that play a sequence on a walking driver has them: HeavyLanding, SkillRoll, CrouchJump, Slide BoostOut)
			if ( !inSequence && RailFromGround( here, magnitude, angle ) is { } toRail ) return toRail;
			// CrouchConduit (Input.CrouchEnter = Left Ctrl pressed): running (Character.IsRunning, faster than 4 m/s) slides, else crouches
			// the Locomotion node into Vault IF Input.Jump & !FaithLoco.IsWalkingOrRunning (2 m/s or slower); faster, the jump comes first
			if ( JumpPressed && !inSequence && ducks == Ducks.None && new Vector2( velocity.x, velocity.y ).Length <= 2 )
			{
				AnalyzeForVault( here, velocity, magnitude, angle );
				if ( VaultEntry( here, 0, new Vector2( velocity.x, velocity.y ).Length ) && BeginVault( here, velocity ) ) return VaultStep( here, dt );
			}
			Duck( floor, magnitude, move, dt );
			// into the UncontrolledSlide node: Slide Start in its SlideOut window, Slide and Crouch at once, CrouchWalk IF UncontrollableSlide.EnterDelayed
			if ( seq is null && SlipEnter && (ducks == Ducks.Slide ? FaithPoses.Sequence( "CrouchSlideSeq" ) is not { } slideStart || slideTick >= slideStart.Ticks || slideStart.Open( "SlideOut", slideTick )
				: ducks == Ducks.Crouch && slideToCrouchTick < 0 && (magnitude <= 1.5e-5f || SlipEnterDelayed)) )
			{ BeginSlip( Slips.Slide, ducks == Ducks.Slide ? 8 : 16 ); return SlipDrive( here, move, floor ?? 0, dt ); }
			// the Slide BoostOut node began this step (Duck): none of the Locomotion node's ways this step (its dash took the same press)
			if ( seq is not null && seqTick <= 0 && ReferenceEquals( seq, boostSeq ) ) return velocity * Metre + Vector3.Down * (floor ?? 0) / dt;
			// the Slide BoostOut and CrouchJump nodes have no Jump way out (their walking drivers walk her on below)
			// ... nor has a sequence without a JumpBranch (the late crouch landings: MoveOut, above). Ours: a press before a JumpBranch opens jumps at once
			// (FallingLandFailNoDamageSeq, ticks 0..4; the game keeps it, Input.Jump.Buffered, for how long is not traced)
			bool nodeHolds = seq is not null && (ReferenceEquals( seq, boostSeq ) || ReferenceEquals( seq, crouchJumpOn ) || inSequence && !seq.Branches.Any( b => b.What == "JumpBranch" ));
			bool jumpWanted = JumpPressed && !nodeHolds && ducks != Ducks.Slide && !(ducks == Ducks.Crouch && (move.x < 0 || MathF.Abs( move.y ) > 0.5f && move.x <= 0));
			if ( jumpWanted || floor is null )
			{
				// a jump (MovementSystem.JumpDatabase by speed; crouched: CrouchJump's JumpCrouchDriver) or a step off (FallingDriver: no height, her own speed)
				bool jumps = jumpWanted;
				// CrouchJump Node (from Crouch: TimeScaleBlend 20; from CrouchWalk: 10) plays CrouchJumpStillChooser by Input.LeftStickForward and
				// MovementSystem.CanNotStand: forward and room -> CrouchJump, still and room -> CrouchJumpStillSeq, no room -> CrouchJumpNoStandSeq
				bool crouchJump = jumps && ducks == Ducks.Crouch, crouchWalks = held.Move.Length > 0.01f; FaithSequence crouchJumpSeq = null;
				if ( crouchJump ) { bool forward = held.Move.x > 0.5f, noStand = !CanStand(); crouchJumpSeq = FaithPoses.Sequence( noStand ? "CrouchJumpNoStandSeq" : forward ? "CrouchJump" : "CrouchJumpStillSeq" ); }
				// the still and no-room crouch jumps leave no floor: their driver is the clip's own (AnimationCrouchCollisionDriver, crouched), then
				// the CrouchWalkDriver; only CrouchJump's is a jump (FallingDriver JumpCrouchDriver)
				if ( crouchJumpSeq is not null && floor is not null && crouchJumpSeq.DriverAt( 0 )?.StartsWith( "FallingDriverAsset" ) != true )
				{
					seq = crouchJumpOn = crouchJumpSeq; seqTick = 0; seqNodeDriver = null; seqYaw = Controller.EyeAngles.yaw; seqSteers = false; seqHeavy = false;
					rollArc = null; seqOutBlend = -1; missNode = null; pair = null; ducks = Ducks.None; Change( crouchWalks ? 10 : 20 ); shows = Shows.Sequence; node = -1;
					return velocity * Metre + Vector3.Down * (floor ?? 0) / dt;
				}
				var setting = FaithDrivers.Falls.GetValueOrDefault( jumps ? (ducks == Ducks.Crouch ? "JumpCrouchDriver" : FaithDrivers.JumpDriver( new Vector2( velocity.x, velocity.y ).Length )) : "FallingDriver" );
				if ( setting is not null )
				{
					// out of a roll that ran off an edge (its MoveOut): the Fall node, on along the arc the roll was on (ours: the arc kept, not begun anew)
					airborne = true; arc = !jumps && rollArc is not null ? rollArc : FaithArc.Begin( setting, F( here / Metre ), F( velocity ), F( ahead ), FaithDrivers.Gravity ); rollArc = null; meant = null;
					if ( low && ducks == Ducks.None && CanStand() ) low = false; // off a sequence that collides crouched: standing in the air (a crouch jump stays low)
					Stand();
					// a jump's take-off reads this frame's jump ledge (the analysis runs every frame in the game): the jump assist
					if ( jumps ) { AnalyzeForVault( here, velocity, magnitude, angle ); assistNote = "-"; JumpAssist( here ); }
					jumpStartZ = here.z; rollTaps = 0; seq = null; jumpStart = here; if ( jumps ) { hasJumped = true; currentMove = 2; } // Character.JumpStartPosition; the Jump node's Wallrun.HasJumped; the jump sequence's CurrentMove
					if ( jumps ) Controller.PreventGrounding( 0.2f );
					var flatV = velocity with { z = 0 }; float sp = flatV.Length;
					float mAngle = sp > 1e-3f ? MathF.Atan2( Vector3.Dot( flatV, right ), Vector3.Dot( flatV, ahead ) ) : 0;
					airSeq = jumps ? crouchJumpSeq ?? JumpSequence( sp, mAngle ) : null; falls = !jumps; airTick = 0; fallX = mAngle; deathFall = 0; crouchJumpOn = crouchJumpSeq;
					if ( airSeq is not null || falls ) { Change( crouchJumpSeq is not null ? (crouchWalks ? 10 : 20) : jumps ? 15 : 10 ); shows = Shows.Air; node = -1; }
					else ShowClip( TakeOff( setting.Name ), false, Loop( setting.Name ), 15 );
					ticksDue = 0; turnDue = 0;
					arc.Time += dt * arc.TimeScale; var to = S( arc.At( arc.Time ) ) * Metre; meant = to;
					return (to - here) / dt;
				}
			}
			// the Locomotion node into UncontrolledSlideStart IF UncontrollableSlide.EnterDelayed (AccelBlend 16), after its Jump
			if ( !inSequence && ducks == Ducks.None && SlipEnterDelayed ) { BeginSlip( Slips.Start, 16 ); return SlipDrive( here, move, floor ?? 0, dt ); }
			// the Locomotion node into Springboard IF Springboard.IsAllowed & Input.JumpHold & Springboard.HasSighting: after its Jump transition
			// (a fresh press jumps), e.g. landed on an obstacle's top with Space still held, once she is past its edge (kernel: within 1 m, 0.5 s)
			// the Locomotion node into StartDash (after its Jump and the missed attacks, before the Springboard on JumpHold): Shift
			// the Locomotion node into MeleeMissFlowAttack Node (Input.ComboOrFlowAttackX: light) and MeleeMissMoveEnemy Node (Input.MoveEnemyAttackY:
			// heavy), ENTRY MovementSystem.HasFloor & !FoundPropBool & !Disarm.TriggerAttacked & !Menu.ArmShouldBeUp & !Character.ForceWalking &
			// !Disarm.HasAttackTarget: no props, disarms, menus or forced walking in the mount; the attack-target search is not traced (with a
			// target the game attacks the enemy instead)
			// Query.EnterDisarm (COMBAT_MAP 2a) every step on her floor: the nearest enemy her attack can take; with one an attack is the pair
			meleeTarget = inSequence || ducks != Ducks.None ? null : MeleeTarget( here );
			if ( !inSequence && ducks == Ducks.None && floor is not null && (LightPressed || HeavyPressed) && meleeTarget is not null && BeginPair( LightPressed, here, floor ) )
				return velocity * Metre + Vector3.Down * (floor ?? 0) / dt;
			if ( !inSequence && ducks == Ducks.None && floor is not null && meleeTarget is null && (LightPressed || HeavyPressed) && BeginMiss( LightPressed, here, ahead, right, floor ) )
				return velocity * Metre + Vector3.Down * (floor ?? 0) / dt;
			if ( !inSequence && ducks == Ducks.None && DashPressed && BeginDash( here, ahead, right, move, floor, dt ) is { } dashed ) return dashed;
			if ( !inSequence && ducks == Ducks.None && held.Jump && SpringboardAllowed( here ) )
			{
				seq = null; Stand(); Controller.PreventGrounding( 0.2f );
				if ( BeginSpringboard( here, dt ) is { } sprung ) return sprung;
			}
			// Input.IsSprinting: Left Shift with MatchValidState 0 = while the key is UP (as "Input.Keybord Not W/A/D Matcher"), so she sprints
			// unless it is held; holding it walks. s&box's "run" is Left Shift.
			bool sprint = !held.Walk;
			// sliding: SlideUnlockDriver (Unlock.LongSlide taken as unlocked, as the fast roll) else SlideDriver; crouched: CrouchWalkDriver
			var s = ducks switch { Ducks.Slide => FaithDrivers.LongSlide ?? FaithDrivers.Slide, Ducks.Crouch => FaithDrivers.Crouch, _ => sprint ? FaithDrivers.Sprint : FaithDrivers.Walk } ?? FaithDrivers.Walk;
			// a sequence on a walking driver goes by that driver's settings: the late crouch landings (FallingLandFailRunningSeq to tick 98, SoftLandingRunning-
			// FastImpactSeq to 45) and the crouch jumps' ends by CrouchWalkDriver, 2 m/s (user 2026-12-25: she slid along at her running speed)
			bool withStickOn = true;
			if ( inSequence && (seq.DriverAt( seqTick ) ?? seqNodeDriver) is { } walker && walker.StartsWith( "WalkingDriverAsset:" ) && FaithDrivers.WalkDrivers.TryGetValue( walker["WalkingDriverAsset:".Length..].Split( '|' )[0], out var own ) )
			{ s = sprint ? own.Sprint ?? own.Setting : own.Setting; withStickOn = own.Stick; }
			velocity = WalkTicks( s, ahead, right, withStickOn ? stick : Vector3.Zero, withStickOn ? magnitude : 0, withStickOn ? angle : 0, dt );
			if ( ducks == Ducks.None ) { ResetMoves(); currentMove = 1; } // the Locomotion node's Query.ResetMoves and CurrentMove Walk
			else currentMove = ducks == Ducks.Slide || slideToCrouchTick >= 0 ? 6 : 19; // Slide Start / Slide / SlideToCrouch: 6; Crouch / CrouchWalk: 19 (their IntegerGameStateTags)
			// on her floor: down onto it within the step (the walking driver's floor snap, 0x142f3bd90, keeps her on it)
			return velocity * Metre + Vector3.Down * (floor ?? 0) / dt;
		}
		return velocity * Metre;
	}

	static float Wrap( float d ) { while ( d > 180 ) d -= 360; while ( d < -180 ) d += 360; return d; }

	// the FallToDeath node (1) and FallToDeathLoop (2), their tick (the air step and the pose)
	int deathFall; float deathTick;

	// Faith.Stand (read 2026-12-21; FAITH_MAP 2b): the Idle node plays NewLocoStandLayer's FaithStandPose_Chooser - Loco_Stand_360 at
	// FaithLoco.StandYawExpression, or (StandMirroredBool) its MirrorController at StandYawInvertedExpression. Its ways, after its first update,
	// blend 14 ticks: TurnLeft (ENTRY StandTurnLeftBool & !StandMirroredBool), TurnRight (StandTurnRightBool & !StandMirroredBool),
	// StandMirroredTurnLeft (IF StandTurnLeftBool; ENTRY StandMirroredBool), StandMirroredTurnRight (StandMirroredBool & StandTurnRightBool).
	// The turns play their SignalBlendArray by FaithLoco.TurnYawExpression and go back to Idle at their end (blend 16); TurnRight sets
	// StandMirroredBool, StandMirroredTurnLeft clears it (their BoolGameStateTags, kept on leaving): the mirrored idle is the same clip
	// mirrored. The Idle node's tag holds FaithLoco.IsTurning false (its default is true). Her trajectory keeps the look (the Locomotion
	// node's steering mode 0) and the stand clip turns her body back round it (Loco_Stand_360's hips at -67 deg at phase 0.25, +68 at
	// 0.75), so she stands still while the look goes up to 90 deg either way, then turns. Not built: the layer's Loco_Stand_UpperBody_Add
	// and CameraNoiseAdd additives.
	float lastTurnYaw = float.NaN, lastIdleYaw = float.NaN, standYawPhase = 0.5f, turnYawPhase = 0.5f, standTurnTick, standTurnSignal, standIdleTicks;
	int standTurn; bool standTurnLeft, standTurnRight, inStand;
	static readonly string[] StandTurnNodes = { null, "StandTurnLeft_Blend_Array", "StandTurnRight_Blend_Array", "StandMirroredTurnLeft_Blend_Array", "StandMirroredTurnRight_Blend_Array" };

	/// <summary>
	/// The locomotion expression kernel c1170800 (re-decoded 2026-12-21: its ComputePercentage bounds are -pi..pi, not the 0 / 0 read before):
	/// StandYawExpression = ComputePercentage(-pi, pi, wrap(LastTurnYaw - LookYaw)); StandTurnLeftBool = that < 0.25, StandTurnRightBool =
	/// that >= 0.75; StandYawInvertedExpression = 1 - that; TurnYawExpression likewise from LastIdleYaw as it was before this update; then
	/// LastTurnYaw := LookYaw while FaithLoco.IsTurning, LastIdleYaw := LookYaw while not. Degrees, left positive: s&box's yaw and the game's
	/// agree (TurnLeft begins from the stand clip at phase 0.25, where her body is turned right of the look).
	/// </summary>
	void StandKernel()
	{
		float look = Controller.EyeAngles.yaw;
		if ( float.IsNaN( lastTurnYaw ) ) { lastTurnYaw = look; lastIdleYaw = look; }
		if ( shows != Shows.Stand ) inStand = false;
		bool turning = !(shows == Shows.Stand && inStand && standTurn == 0);
		static float Percent( float deg ) => Math.Clamp( (Wrap( deg ) * MathF.PI / 180 + MathF.PI) / (2 * MathF.PI), 0, 1 );
		standYawPhase = Percent( lastTurnYaw - look ); turnYawPhase = Percent( lastIdleYaw - look );
		standTurnLeft = standYawPhase < 0.25f; standTurnRight = standYawPhase >= 0.75f;
		if ( turning ) lastTurnYaw = look; else lastIdleYaw = look;
	}

	/// <summary>
	/// The player's body as she sees it in first person (WearsPlayer): a copy of each of its renderers (body and clothes: model, materials, tint,
	/// body groups, material group), made again when the clothes change, placed where the body is and posed as it is with the head and every
	/// bone under it shrunk to nothing; on only in her own first-person view.
	/// </summary>
	void WornView( Transform[] pose, Model model )
	{
		bool firstPerson = !IsProxy && !(Controller?.ThirdPerson ?? false);
		var parts = worn.GameObject.Components.GetAll<SkinnedModelRenderer>( FindMode.EnabledInSelfAndDescendants ).Where( r => r.Model is not null ).ToList();
		if ( parts.Count != wornViewParts || !wornViewRoot.IsValid() || !wornView.IsValid() || wornView.Model != model )
		{
			if ( wornViewRoot.IsValid() ) wornViewRoot.Destroy();
			wornViewRoot = new GameObject( GameObject, true, "s&box body (first person)" ) { NetworkMode = NetworkMode.Never }; wornView = null;
			foreach ( var r in parts.OrderBy( r => r == worn ? 0 : 1 ) )
			{
				var c = new GameObject( wornViewRoot, true, r.GameObject.Name + "_1p" ) { NetworkMode = NetworkMode.Never }.AddComponent<SkinnedModelRenderer>();
				c.UseAnimGraph = false; c.Model = r.Model; c.MaterialOverride = r.MaterialOverride; c.Tint = r.Tint; c.BodyGroups = r.BodyGroups; c.MaterialGroup = r.MaterialGroup;
				c.RenderType = ModelRenderer.ShadowRenderType.Off;   // the body itself casts the shadow
				if ( r == worn ) wornView = c; else c.BoneMergeTarget = wornView;
			}
			wornViewParts = parts.Count;
			// the head and everything under it (eyes, ears, lids; what clothes hang on them)
			var all = model.Bones.AllBones.ToArray(); headBone = new bool[all.Length];
			foreach ( var b in all ) for ( var up = b; up is not null; up = up.Parent ) if ( up.Name == "head" ) { headBone[b.Index] = true; break; }
		}
		wornViewRoot.Enabled = firstPerson;
		if ( !firstPerson || !wornView.IsValid() || wornView.SceneModel is not { } vm || !vm.IsValid() ) return;
		wornView.WorldTransform = worn.WorldTransform;
		// the head shrunk away (as her own first-person set has none)
		for ( int i = 0; i < pose.Length && i < headBone.Length; i++ ) vm.SetBoneOverride( i, headBone[i] ? pose[i].WithScale( 0.001f ) : pose[i] );
	}

	/// <summary>The Faith.Stand flow this frame: the Idle node's ways, a turn and its end, the stand pose.</summary>
	void StandStep( float dt )
	{
		if ( !inStand ) { inStand = true; standTurn = 0; standIdleTicks = 0; }
		if ( standTurn == 0 && standIdleTicks > 0 )
		{
			int to = standTurnLeft && !standMirrored ? 1 : standTurnRight && !standMirrored ? 2 : standMirrored && standTurnLeft ? 3 : standMirrored && standTurnRight ? 4 : 0;
			if ( to > 0 && FaithPoses.StandArray( StandTurnNodes[to] ) is not null )
			{
				standTurn = to; standTurnTick = 0; standTurnSignal = turnYawPhase; Change( 14 );
				if ( to == 2 ) standMirrored = true; else if ( to == 3 ) standMirrored = false;
				standNote = $"{StandTurnNodes[to]} at {turnYawPhase:0.00}";
			}
		}
		if ( standTurn == 0 ) standIdleTicks += dt * 60;
		if ( standTurn > 0 && FaithPoses.StandArray( StandTurnNodes[standTurn] ) is { } arr )
		{
			standTurnTick += dt * 60;
			// the signal: TurnYawExpression as the node began (INFERRED: the controller's damping, 0.1, not read - held); the node's end: the
			// items' EndTime by weight, each item at the same phase of its own (INFERRED, as the sync-point blends)
			var w = arr.Weights( standTurnSignal ); float end = 0; for ( int i = 0; i < w.Length; i++ ) end += w[i] * arr.Items[i].EndTime;
			end = MathF.Max( end, 1 ); float phase = Math.Clamp( standTurnTick / end, 0, 1 );
			if ( standTurnTick < end )
			{
				for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 0 && FaithPoses.Get( arr.Items[i].Clip ) is { } tc ) target.Add( tc, MathF.Min( phase * arr.Items[i].EndTime / 60, tc.Length ), false, w[i] );
				return;
			}
			standTurn = 0; standIdleTicks = 0; Change( 16 );
		}
		// FaithStandPose_Chooser: Loco_Stand_360 at StandYawExpression, or its mirror at StandYawInvertedExpression
		if ( standMirrored && FaithPoses.Get( FaithClips.Stand + FaithMirror.Suffix ) is { } ms ) target.Add( ms, ms.Length * (1 - standYawPhase), false, 1 );
		else if ( FaithPoses.Get( FaithClips.Stand ) is { } st ) target.Add( st, st.Length * standYawPhase, false, 1 );
	}
	string standNote = "-";

	/// <summary>
	/// Disarm.HasAttackTarget (Query.EnterDisarm, COMBAT_MAP 2a): of the enemies (Animatable.Type Enemy, not dead, not AI.DisableDisarm) the
	/// nearest that passes the Melee Filter (0x142eddee0): in her frame within MaxAttackDistanceXZ across (Faith's kernel on her floor: lerp(3,
	/// 3.6) by her speed 4 to 6 m/s; up to 1 m more for one more than 1 m below her), no more than MaxAttackHeight (2 on her floor) below and
	/// MinAttackHeight (the enemy's: 1) above, within MaxAttackAngle / 2 (140 / 2) of her facing, and a sweep from her point (0.88 m up) to
	/// theirs (0.32 m up) not blocked. The sweep's shape is not read (0x142f17570): a ray here, INFERRED. Nearest by the two points.
	/// </summary>
	CatalystEnemy MeleeTarget( Vector3 here, bool air = false, float fallSpeed = 0 )
	{
		float speed = new Vector2( velocity.x, velocity.y ).Length, reach = 3 + 0.6f * Math.Clamp( (speed - 4) / 2, 0, 1 );
		// in the air (not Character.CloseToFloor) the kernel's MaxAttackHeight is lerp(4, 7, fall speed / 7) and MaxAttackAngle lerp(140, 180,
		// fall speed / 5), the fall speed max(-vertical, 0) in m/s (b95e0800 L287 -> 143..154); on her floor 2 and 140
		float below = air ? 4 + 3 * Math.Clamp( fallSpeed / 7, 0, 1 ) : 2, half = (140 + 40 * Math.Clamp( air ? fallSpeed / 5 : 0, 0, 1 )) / 2; const float above = 1;
		var face = Rotation.FromYaw( BodyYaw() );
		var me = here + Vector3.Up * (currentMove == 6 ? 0 : 0.88f) * Metre; CatalystEnemy best = null; float nearest = float.MaxValue;
		foreach ( var e in Scene.GetAllComponents<CatalystEnemy>() )
		{
			if ( !e.IsValid() || !e.Attackable ) continue;
			var d = (e.WorldPosition - here) / Metre; float h = d.z, across = new Vector2( d.x, d.y ).Length, r = reach;
			if ( h <= -1 && below > 1.00002f ) r += Math.Clamp( (-h - 1) / (below - 1), 0, 1 );
			if ( across >= r || h < -below || h > above ) continue;
			if ( MathF.Abs( MathF.Atan2( Vector3.Dot( d, face.Left ), Vector3.Dot( d, face.Forward ) ) ) * 180 / MathF.PI >= half ) continue;
			var them = e.WorldPosition + Vector3.Up * 0.32f * Metre;
			if ( Scene.Trace.Ray( me, them ).IgnoreGameObjectHierarchy( GameObject ).IgnoreGameObjectHierarchy( e.GameObject ).WithoutTags( "player", "trigger" ).Run().Hit ) continue;
			float dd = (them - me).LengthSquared; if ( dd < nearest ) { nearest = dd; best = e; }
		}
		return best;
	}

	/// <summary>
	/// The situation of an attack (0x142f02320; FutureDamage.DamageType = 1 << it), from her move and her height above the enemy: above (in the
	/// moves of mask 0x2c53ffbc and more than 0.32 m up), high (0x2c10ffbc, 2.62 m); over 4.5 m: 9. Zipline 16, Swing 14, SwingAround 15,
	/// Springboard 12, Wallrun 8; not high: move 6 -> 4, move 19 -> 7, Vault 13, above -> speedy ? 6 : 3, else speedy ? 5 : 2; high -> 9. The game
	/// also takes the move tracker's previous move where she is above; the mount has her current move only.
	/// </summary>
	int Situation( float heightAbove, bool speedy )
	{
		int m = Math.Clamp( currentMove, 0, 31 ); bool aboveIt = ((1 << m) & 0x2c53ffbc) != 0 && heightAbove > 0.32f, high = ((1 << m) & 0x2c10ffbc) != 0 && heightAbove > 2.62f;
		if ( heightAbove > 4.5f ) return 9;
		switch ( m ) { case 29: return 16; case 13: return 14; case 21: return 15; case 22: return 12; case 8: return 8; }
		if ( high ) return 9;
		return m switch { 6 => 4, 19 => 7, 3 => 13, _ => aboveIt ? (speedy ? 6 : 3) : (speedy ? 5 : 2) };
	}

	/// <summary>
	/// A paired attack on the target (COMBAT_MAP 2b): its situation, kind (heavy: 1 move attack; light: 0 flow attack, 2 combo in situations 2, 3
	/// and 7), its damage from the enemy's damage maps and whether it is fatal, the pair the enemy's melee tables come to for all that, the tick it
	/// is entered at for her ticks to target, and both halves begun. Unlock.FlowAttack and the power attacks are taken as unlocked (the full move
	/// set, as the fast roll); Character.InFlow is not built (false); Finisher.IsAllowed false (finishers are not built).
	/// </summary>
	bool BeginPair( bool light, Vector3 here, float? floor, bool chain = false )
	{
		var e = meleeTarget; if ( e is null ) return false;
		var face = Rotation.FromYaw( BodyYaw() ); var ef = Rotation.FromYaw( e.WorldRotation.Yaw() );
		var toE = (e.WorldPosition - here) / Metre; var fromE = -toE; float heightAbove = fromE.z;
		float speed = new Vector2( velocity.x, velocity.y ).Length;
		// Disarm.IsSpeedyAttack = FlowAttackCooldown > 120 (not kept: taken as met) & IsSprinting & MovingSpeedXZ > 6 & LeftStickForward
		bool speedy = !held.Walk && speed > 6 && held.Move.x > 0.5f;
		int situation = Situation( heightAbove, speedy ), kind = !light ? 1 : situation is 2 or 3 or 7 ? 2 : 0;
		// the power attacks: the special ones in situations 9, 14 and 16 (all taken as unlocked)
		var (hp, fatal) = e.MeleeDamage( situation, kind, true, false );
		float H = e.AntHealth, A = MathF.Max( hp, 1e-3f ); var combo = e.ComboStates( hp, situation );
		// Disarm.LeftStick.Direction (kernel b95e0800): light 4; stick forward 0, left 2, right 3, back 1 (Unlock.MoveEnemyBack: unlocked), none 4
		var mv = held.Move; int stickDir = light ? 4 : mv.x > 0.5f ? 0 : mv.y > 0.5f ? 2 : mv.y < -0.5f ? 3 : mv.x < -0.5f ? 1 : 4;
		float attackAngle = MathF.Atan2( Vector3.Dot( toE, face.Left ), Vector3.Dot( toE, face.Forward ) );
		float localToPlayer = MathF.Atan2( Vector3.Dot( fromE, ef.Left ), Vector3.Dot( fromE, ef.Forward ) );
		float State( string n ) => n switch
		{
			"Ai.Archetype" => e.AntArchetype, "Finisher.IsAllowed" => 0,
			"FutureDamage.DamageType" => situation, "FutureDamage.IsFatalAttack" => fatal ? 1 : 0, "FutureDamage.AttackType" => kind,
			"Melee.AttackAngle" => attackAngle, "Wallrun.Obstacle.Type" => lastWallSide, "Disarm.LeftStick.Direction" => stickDir,
			"Character.AimPitch" => -Controller.EyeAngles.pitch * MathF.PI / 180, "Disarm.AttackHeight" => heightAbove, "Ai.LocalAngleToPlayer" => localToPlayer,
			"Character.IsStunned" or "Ai.BeatdownStateActive.Bool" => 0,
			// the enemy kernel's combo rules (922c0800, straight-line operand reads: COMBAT_MAP 2b)
			"Combo.WillResultInTakedown" => combo.Takedown ? 1 : 0, "Combo.HitsUntilTakedown" => combo.HitsUntil, "Combo.HealthInteger.Cached" => combo.HealthInt,
			"Combo.HitsBeforeBlock" => 0, "AI_ComboBlockStep" => combo.BlockStep,
			"RandomComboChooserInteger" => e.AntId % 3 % 2,
			// 922c0800 389-405 (branches followed): health <= MaxCombosAvaliabe (3) ? ceil(H / A) - 1 : (floor((H - 3) / A) mod 2) + 1
			"Character.ComboChooser.Integer" => H <= 3 ? (int)MathF.Ceiling( H / A ) - 1 : (int)MathF.Floor( (H - 3) / A ) % (3 - 1) + 1,
			_ => e.AntInts.TryGetValue( n, out int iv ) ? iv : intStates.GetValueOrDefault( n ),
		};
		// a chain: the enemy's node has to have a way into the new one (Combo / FlowAttack Node: ComboOut -> Combo Node, MeleeHitOut ->
		// MoveAttack Node; the FlowAttack Node's way into itself is Constant.False; the MoveAttack Node has none), its window open on both halves
		bool comboOut = chain && (seq?.Open( "ComboOut", seqTick ) == true || seq?.Open( "ComboTransitionOut", seqTick ) == true) && pair?.MasterOpen( "ComboOut", seqTick ) == true;
		bool hitOut = chain && seq?.Open( "MeleeHitOut", seqTick ) == true && pair?.MasterOpen( "MeleeHitOut", seqTick ) == true;
		if ( chain && (e.PairKind == 1 || (kind == 2 ? !comboOut : !(kind == 1 && hitOut))) ) { pairNote = $"no chain ({(kind == 2 ? "combo" : kind == 1 ? "move" : "flow")} from node {e.PairKind} at {seqTick:0})"; return false; }
		string pn = FaithPoses.MeleeRoot( kind )?.Choose( State, ( n, v ) => e.AntInts[n] = v, Random.Shared );
		if ( FaithPoses.Pair( pn ) is not { SlavePath: { Length: > 1 } } p || FaithPoses.Sequence( p.Key + "_Slave" ) is not { } q ) { pairNote = $"no pair ({pn ?? "none"}: kind {kind}, situation {situation})"; return false; }
		// Disarm.BranchInTicksToTarget (disasm 0x142f286b5): round(60 * distance / clamp(speed + 2, 4, 10)); the distance across, or with the
		// height less 1.2 m once that is over 1.2
		var dd = fromE; float dist = MathF.Abs( dd.z ) <= 1.2f ? new Vector2( dd.x, dd.y ).Length : new Vector3( dd.x, dd.y, MathF.Abs( dd.z ) - 1.2f ).Length;
		float ticksToTarget = MathF.Round( 60 * dist / Math.Clamp( velocity.Length + 2, 4, 10 ) ), entry = chain && kind == 2 && p.ComboInFrom >= 0 ? p.ComboInFrom : p.Entry( ticksToTarget );
		if ( !e.PairStruck( p.Key, entry, GameObject, hp, fatal ) ) { pairNote = $"enemy has no half for {p.Name}"; return false; }
		e.PairKind = kind; pairQueued = 0;
		StartPair( p, q, entry, here ); pairEnemy = e; currentMove = 20; // the DisarmAndAttack Slave Node's CurrentMove tag (20; 26 / 27 by other tags: not split here)
		pairNote = $"{(chain ? pairNote + " > chained " : "")}{(kind == 0 ? "flow" : kind == 1 ? "move" : "combo")} situation {situation} -> {p.Name}{(fatal ? " (takedown)" : "")}, {hp} HP of {H}, ticks to target {ticksToTarget} -> entry {entry:0}";
		return true;
	}

	/// <summary>She is the slave of a pair from now on, at that tick of it.</summary>
	void StartPair( AntPair p, FaithSequence q, float entry, Vector3 here )
	{
		pair = p; pairEnemy = null; pairDoor = null; pairJoined = entry; seq = q; seqTick = entry; seqNodeDriver = null; seqSteers = false; seqHeavy = false; rollArc = null; seqOutBlend = -1; missNode = null;
		// the pair's space in the world: her trajectory now is the slave's at the entry tick
		var at = p.SlavePath[Math.Clamp( (int)entry, 0, p.SlavePath.Length - 1 )]; anchorYaw = BodyYaw() - at.Facing;
		anchorAt = here - Rotation.FromYaw( anchorYaw ) * new Vector3( at.X, at.Y, at.Z ) * Metre;
		seqYaw = anchorYaw + at.Facing; // her pose is drawn against her trajectory (every clip gets one fixed trajectory frame): the body faces the trajectory
		ResetMoves(); Change( 10 ); shows = Shows.Sequence; node = -1;   // into the slave node by a TimeScaleBlend, whose length is not read: 10 ticks
	}

	/// <summary>Where the pair's own space lies in the world by its master, who is somewhere in it now: a door by its hinge, an enemy by its half's way.</summary>
	(float Yaw, Vector3 At)? PairSpace( float now )
	{
		if ( pairDoor.IsValid() ) return (pairDoor.Space.Rotation.Yaw(), pairDoor.Space.Position);
		if ( !pairEnemy.IsValid() || pair.MasterPath is not { Length: > 0 } way ) return null; var m = way[Math.Clamp( (int)MathF.Round( now ), 0, way.Length - 1 )];
		float yaw = pairEnemy.WorldRotation.Yaw() - m.Facing; return (yaw, pairEnemy.WorldPosition - Rotation.FromYaw( yaw ) * new Vector3( m.X, m.Y, m.Z ) * Metre);
	}

	/// <summary>
	/// A step through the pair's slave half. From the tick she joined each tick covers its share of the way to her place against the master (the
	/// anchor moves onto the master's space), which she has at <see cref="AntPair.AlignedBy"/>; there she is held until the pair lets her go
	/// (0x142d03bf0, 0x142d03ef0; until 2026-12-25 the mount took AlignmentStartTime for the beginning of it). After that a walking driver moves
	/// her (ComboAttackSlaveCollisionDriver and the like), else the path again from her place. Her body faces the path's facing (her poses are
	/// drawn against her trajectory). Null: not handled.
	/// </summary>
	Vector3? PairStep( Vector3 here, Vector3 ahead, Vector3 right, Vector3 stick, float magnitude, float angle, float? floor, string driver, float dt )
	{
		var path = pair.SlavePath; float now = seqTick, before = now - dt * 60;
		(float X, float Y, float Z, float Facing, float Base) At( float t ) => path[Math.Clamp( (int)MathF.Round( t ), 0, path.Length - 1 )];
		float by = pair.AlignedBy( pairJoined ), until = pair.HeldUntil( pairJoined );
		if ( before < until && PairSpace( now ) is { } space )
		{
			float left = by - before, w = left <= 1e-3f ? 1 : Math.Clamp( (now - before) / left, 0, 1 );
			anchorYaw += Wrap( space.Yaw - anchorYaw ) * w; anchorAt += (space.At - anchorAt) * w;
		}
		if ( now >= until && driver is not null && driver.StartsWith( "WalkingDriverAsset:" ) && FaithDrivers.WalkDrivers.TryGetValue( driver["WalkingDriverAsset:".Length..].Split( '|' )[0], out var wd ) )
		{
			velocity = WalkTicks( wd.Setting, ahead, right, wd.Stick ? stick : Vector3.Zero, wd.Stick ? magnitude : 0, wd.Stick ? angle : 0, dt );
			var a = At( now ); seqYaw = anchorYaw + a.Facing;
			// what the driver moves her by moves the pair's space with her
			anchorAt += velocity * Metre * dt;
			return velocity * Metre + Vector3.Down * (floor ?? 0) / dt;
		}
		var here2 = At( now ); var want = anchorAt + Rotation.FromYaw( anchorYaw ) * new Vector3( here2.X, here2.Y, here2.Z ) * Metre;
		seqYaw = anchorYaw + here2.Facing;
		// the path's height too (an attack from the air comes down onto them); where it stays level on her floor she is kept on it
		var move = want - here; velocity = move / Metre / dt;
		bool level = MathF.Abs( here2.Z - At( before ).Z ) < 0.002f;
		return move / dt + (level && floor is { } f ? Vector3.Down * f / dt : Vector3.Zero);
	}

	/// <summary>The walking driver in the game's 60 Hz ticks; the frame's turn is shared out over the ticks it runs (none run: it waits).</summary>
	Vector3 WalkTicks( FaithWalkSetting s, Vector3 ahead, Vector3 right, Vector3 stick, float magnitude, float angle, float dt )
	{
		ticksDue = MathF.Min( ticksDue + dt, 0.25f ); int ticks = (int)(ticksDue / Tick); var v = velocity;
		for ( int t = 0; t < ticks; t++ )
		{
			float turn = turnDue / (ticks - t); turnDue -= turn;
			// on what she cannot stand on the stick, the friction and the turn count for nothing (CatalystFaith.UncontrolledSlide.cs)
			v = floorSlips ? SlipOff( v, ahead ) : S( FaithDrivers.WalkStep( s, F( v ), F( ahead ), F( right ), F( stick ), magnitude, angle, turn, Tick ) );
		}
		slipsOff = floorSlips; ticksDue -= ticks * Tick; wasWalking = true; return v;
	}

	/// <summary>
	/// A missed attack (COMBAT_MAP 3e): MeleeMissFlowAttackDatabase (light) or MeleeMissMoveAttackDatabase (heavy) by StandMirroredBool,
	/// Character.MovingSpeedXZ / MovingAngle / IsMoving (MovingSpeedXZ > 0.1); the row's integer chooser (PamIntegerChooserPolicy over
	/// MeleeMiss_Integer_GameState: the pick is the counter, which then steps on) gives the sequence. Its node's CurrentMove 0.
	/// </summary>
	bool BeginMiss( bool light, Vector3 here, Vector3 ahead, Vector3 right, float? floor )
	{
		var flat = velocity with { z = 0 }; float speed = flat.Length;
		float movingAngle = speed > 1e-3f ? MathF.Atan2( Vector3.Dot( flat, right ), Vector3.Dot( flat, ahead ) ) : 0;
		string table = light ? "MeleeMissFlowAttackDatabase" : "MeleeMissMoveAttackDatabase";
		// the game's pick (AntChoices.PickGame: the best-scoring row, the first of equals; the first row when nothing fits)
		string row = FaithPoses.Table( table )?.PickGame( n => n switch
		{
			"StandMirroredBool" => standMirrored ? 1 : 0,
			"Character.MovingSpeedXZ" => speed,
			"Character.MovingAngle" => movingAngle,
			"Character.IsMoving" => speed > 0.1f ? 1 : 0,
			_ => 0,
		} );
		if ( FaithPoses.IntChooser( row ) is not { } chooser ) { missNote = $"no row ({table})"; return false; }
		string counter = chooser.Counter ?? row; int value = intStates.GetValueOrDefault( counter );
		string pick = chooser.Choose( ref value ); intStates[counter] = value;
		if ( FaithPoses.Sequence( pick ) is not { } q ) { missNote = $"no sequence {pick}"; return false; }
		string from = missNode; string to = light ? "MeleeMissFlowAttack Node" : "MeleeMissMoveEnemy Node";
		// the transitions' blends (OverrideBlend): Locomotion into FlowAttack 6 ticks, into MoveEnemy 8; FlowAttack into either 8; MoveEnemy into
		// itself 12, into FlowAttack 8
		int blend = from is null ? (light ? 6 : 8) : from == "MeleeMissMoveEnemy Node" && !light ? 12 : 8;
		seq = q; seqTick = 0; seqNodeDriver = null; seqSteers = false; seqYaw = Controller.EyeAngles.yaw; seqHeavy = false; rollArc = null; seqOutBlend = -1;
		missNode = to; missOutMove = 16; missOutEnd = light ? -1 : 32;
		ResetMoves(); currentMove = 0;
		Change( blend ); shows = Shows.Sequence; node = -1;
		missNote = $"{(light ? "light" : "heavy")} {row} -> {pick} (#{value}, mirrored stance {standMirrored}, {speed:0.0} m/s)";
		return true;
	}

	/// <summary>
	/// Falling.TicksToLand as s&amp;box can tell it (the game's landing prediction is its own; a translation): the floor below her, then her arc
	/// stepped a tick at a time (at most ten seconds) until it is down there.
	/// </summary>
	float TicksToLand()
	{
		if ( arc is null ) return 0;
		var tr = Scene.Trace.Ray( WorldPosition, WorldPosition + Vector3.Down * 100 * Metre ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		if ( !tr.Hit ) return 600;
		for ( int i = 1; i <= 600; i++ ) if ( S( arc.At( arc.Time + i * Tick ) ).z * Metre <= tr.EndPosition.z ) return i;
		return 600;
	}

	/// <summary>Character.LookPitch in radians, up positive (s&amp;box's pitch is down positive), as the constraint last left it.</summary>
	float lookPitch = float.NaN;

	/// <summary>
	/// The camera constraint on her look pitch (PamplonaFeature, 0x142f2b4f0 / 0x142ef97f0): the default (ToolFeatureAsset: -88..88 deg, softness
	/// 20 deg, speed 4 rad/s), narrowed by the PamplonaSteeringTag of what plays that sets one (0x142f22340: min = max(default, tag), max = min(
	/// default, tag), the tag's speed or the default's): the slide start -10..90, the slide -35..90, a roll from tick 22 0..0. Each frame the
	/// look's change is limited: inside the limits so that it stays inside, softened within the softness of the edge it moves towards; outside,
	/// pulled back at the speed. The yaw limit (+-90 from her body) never bites: her body turns with the look.
	/// </summary>
	void LookLimit( float dt )
	{
		if ( FaithPoses.Camera is not { } d || Controller is null ) return;
		float now = -Controller.EyeAngles.pitch * MathF.PI / 180; if ( float.IsNaN( lookPitch ) ) lookPitch = now;
		float lo = d.MinPitch, hi = d.MaxPitch, soft = d.Softness, speed = d.Speed;
		var dy = FaithPoses.CameraYaw ?? (-90, 90, 20); float ylo = dy.MinYaw, yhi = dy.MaxYaw, ysoft = dy.Softness;
		// what plays sets the constraint (the list top: a sequence's own tag where it has one at its tick, else its node's): the Hang node's
		// (-55..88, 6.28 rad/s) and its climbs' / corners' sequences, the JumpFromSplineOrHang node's (-45..45), a sequence's (landings: the
		// stumble FallingLandFail* 0..5 pitch), the wall-climb's CameraConstraintTag (yaw -60..60, pitch -70..90), a vault's, the slide's
		var tag = rail != Rails.None ? (railSeq?.LimitAt( Shown( railTick ) ) ?? FaithPoses.GameNode( RailNodeName() )?.LimitAt( 0 ))   // the ladder / pipe nodes: yaw -360..360 (CatalystFaith.Rails.cs)
			: bar is not null ? BarLimit()
			: zip != Zips.None ? FaithPoses.GameNode( ZipNode )?.LimitAt( 0 )
			: around is not null ? (around.LimitAt( Shown( aroundTick ) ) ?? FaithPoses.GameNode( CornerNode )?.LimitAt( 0 ))
			 : hang != Hangs.None ? (hangSeq?.LimitAt( Shown( hangTick ) ) ?? FaithPoses.HangNode?.LimitAt( 0 ))
			: vault is not null ? vault.LimitAt( Shown( vaultTick ) )
			: wall is not null || wallMove != WallMoves.None ? (wallSeq?.LimitAt( Shown( wallTick ) ) ?? WallNodeLimit())
			: coiled ? FaithPoses.GameNode( "Coil Node" )?.LimitAt( 0 )
			: shows == Shows.Air && JumpsOff( airSeq ) ? FaithPoses.JumpFromHangNode?.LimitAt( 0 )
			: slip != Slips.None ? (slipSeq?.LimitAt( Shown( slipTick ) ) ?? FaithPoses.GameNode( SlipNode )?.LimitAt( 0 ))
			: dashing != Dashes.None ? (dashSeq?.LimitAt( Shown( dashTick ) ) ?? FaithPoses.GameNode( dashNode )?.LimitAt( 0 ))
			: shows == Shows.Sequence && seq is not null ? (seq.LimitAt( Shown( seqTick ) ) ?? (missNode is not null ? FaithPoses.GameNode( missNode )?.LimitAt( 0 ) : null))
			: shows == Shows.Slide ? (FaithPoses.Sequence( "CrouchSlideSeq" ) is { } st && Shown( slideTick ) < st.Ticks ? FaithPoses.SlideStartNode : FaithPoses.SlideNode)?.LimitAt( 0 ) : null;
		if ( tag is not null )
		{
			lo = MathF.Max( lo, tag.MinPitch ); hi = MathF.Min( hi, tag.MaxPitch ); soft = tag.PitchSoftness; if ( tag.Speed > 1e-4f ) speed = tag.Speed;
			ylo = MathF.Max( ylo, tag.MinYaw ); yhi = MathF.Min( yhi, tag.MaxYaw ); ysoft = tag.YawSoftness;
		}
		const float deg = MathF.PI / 180;
		float f = Limited( now - lookPitch, lookPitch, lo * deg, hi * deg, dt * speed, soft * deg );
		lookPitch += f;
		var a = Controller.EyeAngles; a.pitch = -lookPitch / deg;
		// the yaw about her body's facing (0x142f2b4f0: the constraint's yaw is centred on the trajectory's yaw in every steering mode); where
		// her body follows the look (locomotion) it never bites
		float body = BodyYaw(); if ( float.IsNaN( lookYawLast ) ) lookYawLast = a.yaw;
		float vRel = Wrap( lookYawLast - body ) * deg, change = Wrap( a.yaw - lookYawLast ) * deg;
		float fy = Limited( change, vRel, ylo * deg, yhi * deg, dt * speed, ysoft * deg );
		a.yaw = body + (vRel + fy) / deg; lookYawLast = a.yaw;
		Controller.EyeAngles = a;
	}
	float lookYawLast = float.NaN;

	/// <summary>
	/// Her body as shown: BodyYaw, but out of a sequence that kept its own way (seqYaw; the still crouch jump has no steering tag, so a turn of the
	/// mouse during it left the body behind) it turns to her look along the pose's blend out instead of at once (2026-12-22: a 60 deg snap at the
	/// hop's end). Ours: the game's trajectory turn in the Crouch / Locomotion nodes is not traced.
	/// </summary>
	float ShownBodyYaw()
	{
		// the step ended the sequence but the pose has not left it yet (its blend out starts this frame): still the sequence's way
		if ( shows == Shows.Sequence && seq is null ) return lastShownYaw;
		float y = BodyYaw();
		if ( !float.IsNaN( shownYawFrom ) && fade < 1 && shows != Shows.Sequence ) y = shownYawFrom + Wrap( y - shownYawFrom ) * Math.Clamp( fade, 0, 1 ); else shownYawFrom = float.NaN;
		lastShownYaw = y; return y;
	}
	float shownYawFrom = float.NaN, lastShownYaw;

	/// <summary>Her hands are on something in the world: another body wearing her pose puts its own where hers are.</summary>
	bool HandsHold => hang != Hangs.None || rail != Rails.None || around is not null || bar is not null || zip != Zips.None || vault is not null;

	/// <summary>Her body's facing (her trajectory): the hang's, the vault's, the wall's, a landing sequence's, else her look.</summary>
	float BodyYaw() => rail != Rails.None ? railYaw : bar is not null ? barYaw : zip != Zips.None ? zipYaw : around is not null ? aroundYaw : hang != Hangs.None ? hangYawShown : vault is not null ? vaultYaw : wall is not null || wallMove != WallMoves.None ? wallYaw : shows == Shows.Sequence && seq is not null ? seqYaw : Controller.EyeAngles.yaw;

	/// <summary>0x142ef97f0 for one axis: a change L of the value v, limited to [lo, hi] (off when either is past a whole turn), at most s back when outside, softened.</summary>
	static float Limited( float change, float v, float lo, float hi, float s, float soft )
	{
		if ( !(lo > -2 * MathF.PI && hi < 2 * MathF.PI) ) return change;
		bool outside = v > hi || v < lo;
		float f = outside ? MathF.Min( MathF.Max( change, MathF.Min( s, lo - v ) ), -MathF.Min( s, v - hi ) ) : Math.Clamp( change, lo - v, hi - v );
		float room = f >= 0 ? hi - v : v - lo;
		return f * (soft > 0 ? Math.Clamp( room / soft, 0, 1 ) : room > 0 ? 1 : 0);   // room / 0 held to 0..1: nothing with the limits the wrong way round (yaw 360..-360 of the backwards exits off a ladder or pipe: the view is held)
	}

	/// <summary>
	/// The slide and the crouch, from _Faith.Movement: CrouchConduit on Left Ctrl pressed: Slide Start if Character.IsRunning (MovingSpeedXZ > 4),
	/// else crouched. The slide holds while Input.CrouchHold, Input.LeftStickForward (here: W held) and not MovementSystem.AbortSlide (slower
	/// than 4 m/s, or Character.SlidingUphillTimer, +5 a second while going up a slope steeper than y 0.9 faster than 1 m/s, past 1); then
	/// crouched if Ctrl is still held, else standing. Crouched she stands again when Ctrl is let go and there is room above her
	/// (MovementSystem.CanNotStand). The crouched capsule is s&amp;box's DuckedHeight, kept by her (see low): no crouch height is in the data (a stand-in).
	/// </summary>
	void Duck( float? floor, float magnitude, Vector2 move, float dt )
	{
		bool holds = this.held.Duck; var flat = velocity with { z = 0 }; float speed = flat.Length;
		if ( floor is null ) { Stand(); return; }
		if ( ducks == Ducks.None && DuckPressed && seq is null )
		{
			ducks = speed > 4 ? Ducks.Slide : Ducks.Crouch; slideTick = 0; uphill = 0;
			low = true; Change( ducks == Ducks.Slide ? 18 : 20 );
		}
		if ( ducks == Ducks.Slide )
		{
			slideTick += dt * 60;
			bool up = speed > 1 && Vector3.Dot( flat.Normal, floorNormal.WithZ( 0 ).Normal ) < -0.1f && floorNormal.z < 0.9f;
			float next = uphill + (up ? 5 : -5) * dt; bool abort = next > 1 || speed < 4; uphill = Math.Clamp( next, 0, 1 );
			if ( !holds || move.x <= 0 || abort ) { ducks = Ducks.Crouch; slideToCrouchTick = 0; Change( 10 ); return; } // the SlideToCrouch Node (AccelBlend)
			// the Slide node's last way out: Slide BoostOut (no blend of its own in the data: none here)
			if ( DashPressed && BoostOutAllowed() && BeginBoostOut( 0, "slide" ) ) return;
		}
		// SlideToCrouch Node (CrouchSlideToCrouchSeq under the CrouchWalkDriver; read 2026-12-21): Locomotion IF !Input.CrouchHold & !CanNotStand in
		// its MoveOut (ticks 20..30) - straight up into running; else the Crouch Node at EndBranch (30)
		if ( slideToCrouchTick >= 0 && FaithPoses.Sequence( "CrouchSlideToCrouchSeq" ) is { } stc )
		{
			slideToCrouchTick += dt * 60;
			// SlideToCrouch into Slide BoostOut in its JumpBranch window (BlendCurve 16), before its Crouch and Locomotion ways
			if ( DashPressed && stc.Open( "JumpBranch", slideToCrouchTick ) && BoostOutAllowed() && BeginBoostOut( 16, "slide to crouch" ) ) return;
			if ( !holds && stc.Open( "MoveOut", slideToCrouchTick ) && CanStand() ) { slideToCrouchTick = -1; Stand(); return; }
			// into the Crouch node at EndBranch (a point, 30): over the window's own blend (no OverrideBlend on that transition; CrouchSlideToCrouchSeq's
			// EndBranch AccelBlend, 15 ticks). 2026-12-22: it switched to the crouch walk at once - the hips jumped 0.2 m and turned 75 deg in a step
			if ( stc.Open( "EndBranch", slideToCrouchTick ) || stc.Crossed( "EndBranch", slideToCrouchTick - dt * 60, slideToCrouchTick ) || slideToCrouchTick >= stc.Ticks ) { slideToCrouchTick = -1; Change( stc.EndBlend >= 0 ? (int)MathF.Round( stc.EndBlend ) : 15 ); } else return;
		}
		else slideToCrouchTick = -1;
		// Crouch / CrouchWalk -> CrouchToStand Node IF !Input.CrouchHold (its ENTRY !MovementSystem.CanNotStand): CrouchToStandSeq, the node's
		// AnimationStandCollisionDriver (the clip's own motion, standing) and steering mode 0 (along the look); Locomotion IF Input.Moving in MoveOut
		// (22..42), at EndBranch (40) anyway (user 2026-12-21: the crouch to run animation was missing)
		if ( ducks == Ducks.Crouch && !holds && CanStand() )
		{
			Stand();
			if ( seq is null && FaithPoses.Sequence( "CrouchToStandSeq" ) is { } rise )
			{
				seq = rise; seqTick = 0; seqNodeDriver = "CollisionDriverAsset:AnimationStandCollisionDriver"; seqYaw = Controller.EyeAngles.yaw; seqSteers = true; seqHeavy = false;
				rollArc = null; seqOutBlend = -1; missNode = null; pair = null; shows = Shows.Sequence; node = -1;
			}
		}
	}

	void Stand() { if ( ducks == Ducks.None ) return; ducks = Ducks.None; Change( 18 ); }

	/// <summary>
	/// The Slide BoostOut node's ENTRY: Input.DashEnter (the caller: right mouse pressed), Character.LookForward35Bool (|AngleOfVelocityRelativeYaw|
	/// &lt;= 35: her velocity's yaw against her body's, kernel a0350800), Unlock.FastSkillroll (taken as unlocked, as for the rolls) and
	/// !MovementSystem.CanNotStand.
	/// </summary>
	bool BoostOutAllowed()
	{
		var flat = velocity.WithZ( 0 ); float a = 0;
		if ( flat.Length > 1e-4f ) { var body = Rotation.FromYaw( BodyYaw() ); a = MathF.Atan2( Vector3.Dot( flat, body.Left ), Vector3.Dot( flat, body.Forward ) ) * 180 / MathF.PI; }
		bool ok = MathF.Abs( a ) <= 35 && CanStand(); boostNote = $"boost asked: velocity {a:0} deg off her body, room {CanStand()}"; return ok;
	}

	/// <summary>The Slide BoostOut node: SlideBoostOutSeq (its own driver and steering tags), out of the slide or the slide's end.</summary>
	bool BeginBoostOut( int blend, string from )
	{
		if ( FaithPoses.Sequence( "SlideBoostOutSeq" ) is not { } q ) { boostNote = "no SlideBoostOutSeq"; return false; }
		ducks = Ducks.None; slideToCrouchTick = -1;
		seq = boostSeq = q; seqTick = 0; seqNodeDriver = null; seqYaw = Controller.EyeAngles.yaw; seqSteers = false; seqHeavy = false;
		rollArc = null; seqOutBlend = -1; missNode = null; pair = null; shows = Shows.Sequence; node = -1;
		if ( blend > 0 ) Change( blend ); boostNote = $"boost out of the {from}"; return true;
	} // the posture follows on her floor, where there is room

	/// <summary>
	/// Her capsule (s&amp;box units, from the feet up) at a place, for sweeps. Underfoot (her floor, a step's landing) a character is never
	/// something to stand on (the user, 2026-12-20: she climbed onto an enemy's capsule; the game's characters are no floor); in a pair she
	/// does not collide with its other half (the interaction places them against each other).
	/// </summary>
	SceneTrace Sweep( Vector3 from, Vector3 to, bool underfoot = false )
	{
		float r = Controller.BodyRadius, h = coiled ? CoilCapsule( r ) : low ? Controller.DuckedHeight : Controller.BodyHeight;
		var t = Scene.Trace.Capsule( new Capsule( Vector3.Up * (r + Skin), Vector3.Up * MathF.Max( r + Skin, h - r ), r ), from, to ).IgnoreGameObjectHierarchy( GameObject.Root );
		if ( pair is not null && pairEnemy.IsValid() ) t = t.IgnoreGameObjectHierarchy( pairEnemy.GameObject );
		if ( pair is not null && pairDoor.IsValid() ) t = t.IgnoreGameObjectHierarchy( pairDoor.GameObject );
		LayerSweep( ref t );
		return underfoot ? t.WithoutTags( "trigger", "water", "npc" ) : t.WithoutTags( "trigger", "water" );
	}

	/// <summary>
	/// The step-up of her CollisionDriver (CustomCollisionStepUpHeight 0.24 m; the game sweeps it within the move, 0x142f3af70 - its order is not
	/// decoded, so here the usual one): if the horizontal move is blocked by something steep, the move from 0.24 m higher, then down onto a
	/// standable floor; the height to rise this step, or null.
	/// </summary>
	string stepNote = "-";
	/// <summary>Her sweeps' capsule rides this far (s&amp;box units) above her feet, so that moving along her floor does not start inside it.</summary>
	const float Skin = 0.5f;
	/// <summary>The normal of what her last sweep was stopped by, for the jump arc's restart.</summary>
	Vector3? lastHit;

	/// <summary>
	/// Her CollisionDriver, s&amp;box-side: the move as sweeps of her capsule - on her floor the level part slid along what it meets (three
	/// sweeps, as 0x142f3acb0) with the step-up (CustomCollisionStepUpHeight 0.24 m: blocked, the move tried 0.24 m higher and set down
	/// again; still blocked up there it is no step), then down onto the floor; in the air the whole move slid. Her body is set there.
	/// The step's order inside the game's sweep (0x142f3af70) is not decoded; this is the usual one.
	/// </summary>
	void Kinematic( Vector3 move )
	{
		if ( move.Length < 1e-4f ) return; var here = WorldPosition; lastHit = null; stepNote = "-"; LayerBeforeSweeps( ref here );
		Vector3 to;
		if ( slipsOff ) move += Vector3.Down * 2.455f * Metre * MathF.Max( Time.Delta, 1e-4f );   // the walking driver's pull on a floor she cannot stand on
		if ( !airborne )
		{
			to = Slide( here, move.WithZ( 0 ), !slipsOff );
			if ( move.z < 0 ) { var down = Sweep( to, to + Vector3.Up * (move.z - Skin) ).Run(); if ( !down.StartedSolid ) to = down.Hit ? down.EndPosition + Vector3.Up * Skin : down.EndPosition; }
			else if ( move.z > 0 ) { var rise = Sweep( to, to + Vector3.Up * move.z ).Run(); if ( !rise.StartedSolid ) to = rise.EndPosition; }
		}
		else to = Slide( here, move, false );
		WorldPosition = to;
	}

	/// <summary>Her floor as her crouched capsule finds it (the standing one may start inside a low ceiling and find none).</summary>
	float? FloorCrouched() { bool was = low; low = true; var f = Floor(); low = was; return f; }

	Vector3 Slide( Vector3 from, Vector3 move, bool step )
	{
		var at = from; var left = move;
		for ( int i = 0; i < 3 && left.Length > 0.01f; i++ )
		{
			var tr = Sweep( at, at + left ).Run(); if ( tr.StartedSolid ) LayerInside( ref at, left, ref tr );
			if ( tr.StartedSolid ) { stepNote = "inside"; break; } // starting inside something the sweep does not move her (0x142f3bd90: fraction 0)
			if ( !tr.Hit ) { at = tr.EndPosition; break; }
			// a walkable face (the game's collision move, mode 3: normal within 45 deg of up, 0x142ef7490) is slid along, the move keeping its
			// length while it turns less than 65 deg (0.4226); only a steep face is a step to try climbing
			bool walkable = tr.Normal.z >= 0.707f;
			// the walking driver's step variant (0x142f3af70): blocked, it first tries up by the step height, the move, down again
			if ( step && i == 0 && Step( at, left ) is { } stepped ) { at = stepped; stepNote = "step"; break; }
			at = tr.EndPosition + tr.Normal * 0.02f; lastHit = tr.Normal;
			float rest = left.Length * (1 - tr.Fraction); var was = left.Normal;
			left *= 1 - tr.Fraction; left -= tr.Normal * Vector3.Dot( left, tr.Normal );
			if ( step && walkable ) { if ( left.Length > 1e-4f && Vector3.Dot( left.Normal, was ) > 0.4226f ) left = left.Normal * rest; }
			else if ( step ) left = left.WithZ( 0 );
		}
		return at;
	}

	/// <summary>
	/// The step variant of her collision move (0x142f3af70; CustomCollisionStepUpHeight 0.24 m): up by the step height, this step's own move
	/// at that height, then down onto whatever is there (a step's edge too). It counts only if that leaves her higher than
	/// she was and the move got somewhere up there; else null, and the move slides as usual. A face taller than the step stops the raised
	/// move at once, so it is no step.
	/// </summary>
	Vector3? Step( Vector3 at, Vector3 move )
	{
		float most = 0.24f * Metre; var flat = move.WithZ( 0 ); if ( flat.Length < 1e-3f ) return null;
		var up = Sweep( at, at + Vector3.Up * most ).Run(); if ( up.StartedSolid ) return null;
		var top = up.EndPosition; float rose = top.z - at.z; if ( rose < 1e-3f ) return null;
		var along = Sweep( top, top + flat ).Run(); if ( along.StartedSolid || (along.Hit && along.Fraction < 0.05f) ) return null;
		var p = along.EndPosition;
		var down = Sweep( p, p + Vector3.Down * (rose + Skin), true ).Run();
		if ( !down.Hit || down.StartedSolid ) return null; // landing on a step's edge counts too (the game's step variant does not test the normal there)
		var land = down.EndPosition + Vector3.Up * Skin;
		if ( land.z <= at.z + 0.01f ) return null;
		return land;
	}

	/// <summary>MovementSystem.CanNotStand, as s&amp;box can tell it: room for her standing capsule above the crouched one.</summary>
	bool CanStand()
	{
		var from = WorldPosition + Vector3.Up * (Controller.DuckedHeight - Controller.BodyRadius); var to = WorldPosition + Vector3.Up * (Controller.BodyHeight - Controller.BodyRadius);
		return !Scene.Trace.Ray( from, to ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Radius( 0.3f * Metre * 0.9f ).Run().Hit;
	}

	/// <summary>
	/// The Jump node's JumpChooserWrapper: MovementSystem.JumpDatabase by her speed and moving angle, from locomotion (MovementSystem.CurrentMove
	/// = 1 Walk, set by the Locomotion node's tag). Wallrun.Obstacle.Type is given as 3: every ordinary row asks for 3 or 4 and its writer
	/// is not traced (a stand-in). The sequences of one speed share one FallingDriver, so this only chooses what is seen.
	/// </summary>
	FaithSequence JumpSequence( float speed, float movingAngle, int currentMove = 1, int wallType = 3 )
	{
		var t = FaithPoses.Table( "MovementSystem.JumpDatabase" ); if ( t is null ) return null;
		var pick = t.PickGame( n => n switch { "Character.MovingSpeedXZ" or "MovingSpeedXZ" => speed, "MovementSystem.CurrentMove" => currentMove, "Wallrun.Obstacle.Type" => wallType, "Character.MovingAngle" => movingAngle, _ => 0 } );
		return FaithPoses.Sequence( pick );
	}

	/// <summary>The landing impulse now (PamplonaPhysics), advancing its time; 0 when none.</summary>
	float Impulse( float dt )
	{
		// Character.Landing.Weight towards its target: 1 while the Locomotion node plays (its FloatGameStateTag), else 0
		float target = shows is Shows.Stand or Shows.Loco ? 1 : 0;
		landWeight = target > landWeight ? MathF.Min( target, landWeight + dt / 0.05f ) : MathF.Max( target, landWeight - dt / 0.1f );
		if ( landT < 0 ) return 0;
		landT += dt; float t = MathF.Min( landT / 1f, 1 ); if ( landT >= 1 ) landT = -1;
		const float apex = 0.15f;
		float curve = t < apex ? MathF.Cos( (1 - t / apex) * MathF.PI / 2 ) : EaseOut( (t - apex) / (1 - apex) );
		return curve * landStrength * landWeight;
	}

	/// <summary>The game's falling curve for the impulse after its apex: 21 samples, 1 down to 0 (read from the game, 2026-12-19).</summary>
	static readonly float[] Ease = { 1f, 0.973f, 0.961f, 0.943f, 0.917f, 0.881f, 0.832f, 0.769f, 0.690f, 0.599f, 0.5f, 0.401f, 0.310f, 0.231f, 0.168f, 0.119f, 0.083f, 0.057f, 0.039f, 0.027f, 0f };
	static float EaseOut( float x ) { x = Math.Clamp( x, 0, 1 ) * 20; int i = Math.Min( (int)x, 19 ); float u = x - i; return Ease[i] * (1 - u) + Ease[i + 1] * u; }

	/// <summary>The landing additive for the camera joint at a weight: LandAddBlendSpace's sequences (LandAdd, LandAddBwd) by her moving angle.</summary>
	Transform? CameraDip( float weight, float movingAngle, float dt )
	{
		if ( weight <= 1e-4f || FaithPoses.Line( "LandAddBlendSpace" ) is not { } line || camera < 0 ) return null;
		float ticks = dt / Tick; landX += Math.Clamp( movingAngle - landX, -line.XDec * ticks, line.XInc * ticks );
		var w = line.Weights( landX ); Vector3 pos = Vector3.Zero; var rot = System.Numerics.Vector4.Zero; float sum = 0;
		for ( int i = 0; i < w.Length; i++ )
		{
			if ( w[i] <= 0 || FaithPoses.Sequence( line.Sequence[i] ) is not { Cuts.Count: > 0 } q || FaithPoses.Get( q.Cuts[0].Clip ) is not { } c ) continue;
			// the sequence is one tick long and loops: its piece of clip begins at frame From (LandAdd 1.5..2), which is what each tick shows
			var f = SampleBone( c, q.Cuts[0].From / c.Rate, camera ); pos += f.Position * w[i];
			var v = new System.Numerics.Vector4( f.Rotation.x, f.Rotation.y, f.Rotation.z, f.Rotation.w ); if ( sum > 0 && System.Numerics.Vector4.Dot( v, rot ) < 0 ) v = -v; rot += v * w[i]; sum += w[i];
		}
		if ( sum <= 0 ) return null; float len = rot.Length(); var r = len > 1e-6f ? new Rotation( rot.X / len, rot.Y / len, rot.Z / len, rot.W / len ) : Rotation.Identity;
		return new Transform( pos / sum * weight, FaithAdditive.Weighted( r, weight ) );   // the game's additive combine (CatalystFaith.Additive.cs)
	}

	static Transform SampleBone( FaithPoses.Clip c, float time, int bone )
	{
		int n = c.Frames.Length; float f = Math.Clamp( time * c.Rate, 0, n - 1 ); int i = Math.Min( (int)f, n - 1 ), j = Math.Min( i + 1, n - 1 ); float u = f - i;
		return new Transform( Vector3.Lerp( c.Frames[i][bone].Position, c.Frames[j][bone].Position, u ), Rotation.Slerp( c.Frames[i][bone].Rotation, c.Frames[j][bone].Rotation, u ) );
	}

	/// <summary>A sequence's pose at a tick into the target, past its end its last piece of clip over and over.</summary>
	void AddSequence( FaithSequence q, float tick, float w, bool loopLast = false )
	{
		if ( q is null || q.Cuts.Count == 0 || w <= 0 ) return;
		float rawTick = tick;
		var last = q.Cuts[^1]; float lastStart = last.At * 2, lastTicks = (last.To - last.From) / MathF.Max( last.Scale, 1e-3f ) * 2;
		// past its end: the jump's and the fall's (loopLast) go on repeating their last piece (a stand-in: JumpFastSeq has no loop and the Jump
		// node no way out at its end); any other holds its last frame - the shown tick can pass the end before the step hands over, and a
		// repeat from the last piece's start there was a one-frame flick (the wall-climb grab's end, 0.32 m; user 2026-12-21)
		bool wrapped = loopLast && tick > lastStart + lastTicks && lastTicks > 0; if ( wrapped ) tick = lastStart + (tick - lastStart) % lastTicks;
		else if ( lastTicks > 0 ) tick = MathF.Min( tick, lastStart + lastTicks );
		AddCuts( q, tick, w, wrapped );
		if ( !noRecord && ReferenceEquals( outSeq, q ) && outW == w ) { outTick = rawTick; outLoops = loopLast; }
	}

	/// <summary>
	/// A sequence's pieces at a tick: the piece that plays, blended in over its own blend (ClipCut.Blend, ticks from its start) while the piece
	/// before goes on playing (JumpFastSeq: JumpFast3 into JumpFastLoop over ticks 41..72, the overlap the data has; user 2026-12-21: it snapped).
	/// Straight weights over the blend (INFERRED: the BlendCurveAsset's CurveType 3 not read, as for the nodes' blends); a repeated last piece
	/// (wrapped) does not blend in again.
	/// </summary>
	void AddCuts( FaithSequence q, float tick, float w, bool wrapped = false )
	{
		if ( q is null || q.Cuts.Count == 0 || w <= 0 ) return;
		if ( !noRecord && w > outW ) { outW = w; outSeq = q; outTick = tick; outLoops = false; }
		float f = tick * 0.5f; int k = -1; for ( int i = 0; i < q.Cuts.Count; i++ ) if ( f >= q.Cuts[i].At ) k = i;
		var cut = k >= 0 ? q.Cuts[k] : q.Cuts[0]; float into = tick - cut.At * 2;
		float u = !wrapped && k >= 1 && cut.Blend > 0 && into < cut.Blend && FaithPoses.Get( q.Cuts[k - 1].Clip ) is not null ? Math.Clamp( into / cut.Blend, 0, 1 ) : 1;
		if ( u < 1 && FaithPoses.Get( q.Cuts[k - 1].Clip ) is { } before ) target.Add( before, SequenceFrame( q.Cuts[k - 1], tick ) / before.Rate, false, w * (1 - u) );
		if ( FaithPoses.Get( cut.Clip ) is { } clip ) target.Add( clip, SequenceFrame( cut, tick ) / clip.Rate, false, w * u );
	}

	/// <summary>
	/// LandConduit Node, in its transitions' order (FAITH_MAP 2d): SkillRollFast (Left Ctrl held on landing, tapped at most once in the air,
	/// a drop of more than 1 m: Character.CanSkillRoll; Unlock.FastSkillroll taken as unlocked), SkillRoll (Ctrl held: SoftLandingDatabase),
	/// HeavyLanding (a drop of more than 2 m: MovementSystem.LandHardDatabase); otherwise straight on into locomotion. Drops past 10 m
	/// (DeathLandingHeight) pick the table's death row. The tables pick by Movement.JumpHeight (her height over the jump's start, metres),
	/// Character.MovingAngle, Input.Moving and her speed.
	/// </summary>
	void Land( Vector3 here, Vector3 ahead, Vector3 right, Vector3 stick )
	{
		float height = (here.z - jumpStartZ) / Metre, drop = -height; bool moving = stick.Length > 1e-5f, crouch = held.Duck;
		var flat = velocity with { z = 0 }; float speed = flat.Length;
		float movingAngle = speed > 1e-3f ? MathF.Atan2( Vector3.Dot( flat, right ), Vector3.Dot( flat, ahead ) ) : 0;
		float State( string n ) => n switch
		{
			"Movement.JumpHeight" or "JumpHeight" or "Character.FallingSpeed" or "JumpDistanceY" => height,
			"Character.MovingAngle" or "MovingAngle" => movingAngle,
			"MovementSystem.DeathLandingHeight" or "DeathLandingHeight" => drop > 10 ? 1 : 0,
			"Input.Moving" => moving ? 1 : 0,
			"Character.MovingSpeedXZ" => speed,
			_ => 0,
		};
		string pick = null, nodeDriver = null; bool canRoll = drop > 1, death = drop > 10, rolls = false;
		// LandConduit's first way: UncontrolledSlideStart (its ENTRY UncontrollableSlide.Enter) IF !DeathLandingHeight, AccelBlend 16
		slipIn = PamUncontrollableSlideEntity.At( Scene, here ); if ( SlipEnter && !death ) { BeginSlip( Slips.Start, 16 ); return; }
		if ( canRoll && !death && crouch && rollTaps <= 1 ) { pick = FaithPoses.Table( "SkillRollFastDatabase" )?.PickGame( State ); nodeDriver = "CollisionDriverAsset:AnimationCrouchCollisionDriver|crouch"; rolls = true; }
		else if ( canRoll && !death && crouch ) { pick = FaithPoses.Table( "SoftLandingDatabase" )?.PickGame( State ); rolls = true; }
		else if ( drop > 2 ) pick = FaithPoses.Table( "MovementSystem.LandHardDatabase" )?.PickGame( State );
		// LandConduit's Slide Start, after the rolls and the heavy landing: its ENTRY Input.CrouchHold & !Character.ForceWalking, IF
		// Character.IsMoving (MovingSpeedXZ > 0.1), AccelBlend 8 (2026-12-22): a coil held into the landing, or any landing with Ctrl held, slides
		// ... and its last: the Crouch node IF MovementSystem.CanNotStand (AccelBlend 8), landed where she cannot stand
		if ( pick is null ) { if ( crouch && speed > 0.1f ) { ducks = Ducks.Slide; slideTick = 0; uphill = 0; low = true; slideToCrouchTick = -1; Change( 8 ); } else if ( !CanStand() ) { ducks = Ducks.Crouch; low = true; slideToCrouchTick = -1; Change( 8 ); } return; }
		seqHeavy = !rolls; // the HeavyLanding node (its Character.Weight.SwanNeck tag); the rolls' nodes have none
		// Character.SkillrollYawNormalized: her look against the way she came since the jump began
		var came = flat.Length > 1e-3f ? flat : ahead; float skillYaw = MathF.Atan2( Vector3.Dot( came, right ), Vector3.Dot( came, ahead ) );
		pick = FaithPoses.Choose( pick, -skillYaw );
		if ( FaithPoses.Sequence( pick ) is not { } q ) return;
		seq = q; seqTick = 0; seqNodeDriver = nodeDriver; seqSteers = false; seqYaw = Controller.EyeAngles.yaw; rollSeq = rolls ? q : null; rollArc = null;
		if ( rolls ) { jumpStart = WorldPosition; jumpStartZ = WorldPosition.z; }   // the SkillRoll nodes: Character.JumpStartPosition := her position
		// the SkillRoll / SkillRollFast nodes' drivers (read 2026-12-21): CollisionDriver AnimationCrouchCollisionDriver over the whole node (the
		// clip's own motion, crouched capsule) and DriverTag FallingDriver enabled by Character.Falling only; the roll sequences' steering is
		// mode 0 (the trajectory to the look). So on her floor the clip moves her where she looks.
		rollArc = null;   // the FallingDriver (Character.Falling only): see the ground step
		// her body keeps the look it landed with: the roll clip is chosen by that look against the way she came (FallingLandRollChooser)
		Change( 10 ); shows = Shows.Sequence; node = -1; // AccelBlend, 10 ticks
	}

	/// <summary>The sequence's clip motion over this frame (m/s): the way of the piece of clip that plays now.</summary>
	Vector3 SequenceMotion( float dt )
	{
		if ( seq is null || CutAt( seqTick ) is not { } cut || FaithPoses.Get( cut.Clip ) is not { Way: { Length: > 1 } way } c ) return Vector3.Zero;
		float frame = SequenceFrame( cut, seqTick ), before = SequenceFrame( cut, MathF.Max( 0, seqTick - dt * 60 ) );
		Vector3 At( float f ) { f = Math.Clamp( f, 0, way.Length - 1 ); int i = Math.Min( (int)f, way.Length - 2 ); return Vector3.Lerp( way[i], way[i + 1], f - i ); }
		var d = At( frame ) - At( before ); var r = Rotation.FromYaw( seqYaw );
		return (r.Forward * d.x + r.Left * d.y) / dt;
	}

	/// <summary>The sequence whose clip lifts her now and her height where it began (world units).</summary>
	FaithSequence liftFor; float liftBase;
	/// <summary>The trajectory's height (MotionClip.Lift, metres) of the sequence's clip at a tick: what its CollisionDriver lifts her by.</summary>
	float SeqRise( float tick ) => seq is not null && CutAt( tick ) is { } cut && FaithPoses.Get( cut.Clip ) is { Rate: > 0 } c ? c.RiseAt( SequenceFrame( cut, tick ) / c.Rate ) : 0;

	ClipCut CutAt( float tick ) { float f = tick * 0.5f; return seq?.Cuts.LastOrDefault( c => f >= c.At ) ?? seq?.Cuts.FirstOrDefault(); }
	/// <summary>The frame of the cut's clip at a sequence tick (cuts are in 30 fps frames: At in the sequence, From/To in the clip).</summary>
	static float SequenceFrame( ClipCut cut, float tick ) => Math.Min( cut.To, cut.From + (tick * 0.5f - cut.At) * cut.Scale );

	public override void PrePhysicsStep() { } // her step-up is her CollisionDriver's, in the movement step (StepUp)

	public override Transform CalculateEyeTransform()
	{
		var eye = base.CalculateEyeTransform();
		// her CameraJoint as her blended pose has it (the camera rig's joint, CameraRigFeature CameraJointIndex 179)
		// from where she is shown now and her yaw now (not the body's transform: her own update sets it after the controller has asked for the
		// eye, which put the camera a frame behind her)
		if ( model is not null && camera >= 0 && Body.IsValid() ) eye.Position = new Transform( ShownPosition(), ShownBody() ).PointToWorld( model[camera].Position );
		else if ( Animated.IsValid() && Animated.TryGetBoneTransform( "CameraJoint", out var cj ) ) eye.Position = cj.Position;
		return eye;
	}

	/// <summary>
	/// Catalyst's field of view is vertical (CameraRigFeature FovIsHorizontal 0; Camera.FieldOfView, FPSCameraData 59 degrees); s&amp;box's view
	/// takes the camera's own axis, horizontal unless set otherwise, so the same view is given in that axis for the screen's shape.
	/// </summary>
	public override void ModifyCamera( ref CameraView view )
	{
		const float vertical = 59; if ( !IsValid || Scene is null ) return;
		// the CameraJoint rig op (CameraJointAsset in RigOpList1P, its job 0x142f036f0): the animated camera joint's rotation with the look laid
		// on in its own frame - yaw by LookYaw less the reference's yaw, then pitch by LookPitch - blended from the animation alone by
		// Character.Weight.CameraAim (skipped at 0). Her camera joint looks down the model's +X (Frostbite Z), so in s&box terms:
		// (in s&box's third-person view the camera orbits with the look: her animated camera joint is the first-person camera only)
		if ( model is not null && camera >= 0 && Body.IsValid() && Controller is not null && !Controller.ThirdPerson )
		{
			var body = ShownBody(); var animated = body * model[camera].Rotation;   // tilted with her trajectory (CatalystFaith.UncontrolledSlide.cs)
			float relative = Wrap( Controller.EyeAngles.yaw - lastShownYaw );
			var looked = animated * Rotation.From( Controller.EyeAngles.pitch, relative, 0 );
			view.Rotation = cameraAim <= 0 ? animated : Rotation.Slerp( animated, looked, Math.Clamp( cameraAim, 0, 1 ) );
		}
		if ( Scene.Camera is { } cam && cam.FovAxis == CameraComponent.Axis.Vertical ) { view.FieldOfView = vertical; return; }
		float aspect = Screen.Aspect > 0 ? Screen.Aspect : 16f / 9;
		view.FieldOfView = 2 * MathF.Atan( MathF.Tan( vertical * MathF.PI / 360 ) * aspect ) * 180 / MathF.PI;
	}

	protected override void OnUpdate() => Posed();

	/// <summary>A test's record line for this step: time, place and speeds (metres), what she does and shows, posture, camera.</summary>
	void Record( Vector3 wish )
	{
		if ( Recorded is not { } r || r.Count >= 20000 ) return;
		var p = WorldPosition / Metre; var flat = velocity with { z = 0 };
		float camZ = model is not null && camera >= 0 ? model[camera].Position.z / Metre : -1;
		var camAngles = model is not null && camera >= 0 ? model[camera].Rotation.Angles() : default; float camSide = model is not null && camera >= 0 ? model[camera].Position.y / Metre : 0;
		float capTop = Controller.BodyCollider is { } c && c.IsValid() ? (c.End.z + c.Radius) / Metre : -1;
		r.Add( FormattableString.Invariant( $"{Time.Now - ScriptStart:0.000}\t{p.x:0.000}\t{p.y:0.000}\t{p.z:0.000}\t{flat.Length:0.00}\t{wish.z / Metre:0.00}\t{(airborne ? 1 : 0)}\t{shows}\t{node}\t{ducks}\t{seq?.Name ?? "-"}\t{seqTick:0.0}\t{(Controller.IsDucking ? 1 : 0)}\t{capTop:0.00}\t{cameraAim:0.00}\t{camZ:0.000}\t{landPrepare:0.00}\t{lookPitch * 180 / MathF.PI:0.0}\t{rollTaps}\t{(airSeq?.Name ?? (falls ? "fall" : wallSeq?.Name ?? "-"))}\t{stepNote}\t{wallNote}\t{runsAny}{runsWall}{runsClimb}\t{obstacle.Type}:{behind.CanVault}:{behind.Height:0.00}:{behind.Distance:0.00}\t{vaultNote}\t{hangNote}\t{camAngles.pitch:0.00}\t{camAngles.yaw:0.00}\t{camAngles.roll:0.00}\t{camSide:0.000}\t{soundMove}\t{standAddShown:0.00}\t{boostNote}\t{impactNote}\t{lastShownYaw:0.0}\t{blendNote}\t{Controller.EyeAngles.yaw:0.0}\t{Controller.EyeAngles.pitch:0.0}\t{fade:0.00}\t{(airborne ? airTick : seqTick):0.0}" ) );
	}

	/// <summary>Her pose for this frame, made once, in her update (the eye transform is also asked for on the physics step: posing there ran her clips faster).</summary>
	void Posed()
	{
		if ( posedAt == Time.Now || !Body.IsValid() || !Animated.IsValid() || Controller is null ) return; posedAt = Time.Now;
		// her root (AITrajectory) looks down the model's +X like s&box's forward (measured 2026-12-19: root and CameraJoint along the look)
		QuickTurnLook( Time.Delta ); // the quick turn's look-at, before the camera constraint (PamplonaFeature: look-at, then the constraint)
		LookLimit( Time.Delta );
		Body.WorldPosition = ShownPosition();
		// her trajectory: on a wall the driver's; in a landing sequence the way it began (its clip moves her along it: the body turning with
		// the mouse meanwhile made the roll tumble one way and travel another, user 2026-12-20); else her look
		TiltStep( Time.Delta ); Body.WorldRotation = ShownBody();
		// her own eyes in first person: the first-person set, the third-person set (head included) and the hair cloth casting her
		// shadow only. In s&box's third-person view (the controller's ThirdPerson; user 2026-12-21) and to others: the third-person set with her
		// head and hair as anyone sees it, the first-person set off. The hair's plain mesh stays off: the hair is the cloth (CatalystFaith.cs Clothe).
		bool firstPerson = !IsProxy && View.Count > 0 && !(Controller?.ThirdPerson ?? false);
		if ( WearsPlayer )
		{
			// the player's own body is seen (and casts the shadow): hers is posed unseen, in every view (user 2026-12-21: her shadow showed)
			foreach ( var r in Parts ) if ( r.IsValid() ) { r.RenderOptions.Game = false; r.RenderType = ModelRenderer.ShadowRenderType.Off; }
			foreach ( var r in View ) if ( r.IsValid() ) r.Enabled = false;
		}
		else
		{
			OwnBodyAway();
			foreach ( var r in Parts ) if ( r.IsValid() ) { r.Enabled = !r.GameObject.Name.Contains( "_hair" ); r.RenderType = firstPerson ? ModelRenderer.ShadowRenderType.ShadowsOnly : ModelRenderer.ShadowRenderType.On; }
			foreach ( var r in View ) if ( r.IsValid() ) r.Enabled = firstPerson;
			foreach ( var c in Body.Components.GetAll<FrostbiteCharacterCloth>( FindMode.EverythingInDescendants ) ) c.ShadowOnly = firstPerson;
		}
		// on another player's machine: her pose as her own machine sends it; when none has come for a while, as before (CatalystFaith.Network.cs)
		if ( shownPoses.Count > 0 && (!IsProxy || Time.Now - poseGotAt > PoseGone) ) shownPoses.Clear();
		try { if ( IsProxy && shownPoses.Count > 0 ) PoseShown(); else Pose(); } catch ( Exception e ) { if ( !reported ) { reported = true; Log.Warning( $"Faith: pose failed: {e}" ); } }
	}

	// ---- her pose ----

	static string TakeOff( string driver ) => driver switch { "JumpStillDriver" => "JumpStill", "JumpMediumDriver" => "JumpMedium", _ => "JumpFast3" };
	static string Loop( string driver ) => driver == "JumpStillDriver" ? null : "JumpFastLoop";

	/// <summary>Starts a new thing to show, fading from what is shown over the blend's ticks (IBlendAsset.BlendTime).</summary>
	// the Connect her place was last solved from (in her model), as a blend began, and how many movement steps since it was used
	Vector3 placedConnect, connectFrom; int connectAge = 99; bool connectFading; float placedYaw, yawFrom; bool yawFading;
	/// <summary>The yaw she is placed at while what she shows blends: as Blended, the trajectory's turn solved from the shown pose's Connect
	/// goes from the yaw she had as the blend began to the new one by the blend's weight (the hang idle's yaw comes from its own Connect).</summary>
	float BlendedYaw( float yaw )
	{
		float y = yawFading && fade < 1 ? yawFrom + Wrap( yaw - yawFrom ) * fade : yaw;
		if ( fade >= 1 ) yawFading = false;
		placedYaw = y; return y;
	}
	/// <summary>
	/// The Connect to solve her place from while what she shows blends: the trajectory is solved from the shown pose's Connect (the align
	/// drivers, 0x142f3db00: Connect placed and turned, the trajectory from it), so across a blend it goes from the Connect she was placed by
	/// as the blend began to the new one, by the blend's own weight. Without it a clip with Connect elsewhere moved her at once while the
	/// pose blended (the inside corner's Connect is 1.8 m up and 0.32 m out, the shimmy's 1.44 and 0.46: a flick; user 2026-12-21).
	/// </summary>
	Vector3 Blended( Vector3 connect )
	{
		var c = connectFading && fade < 1 ? Vector3.Lerp( connectFrom, connect, fade ) : connect;
		if ( fade >= 1 ) connectFading = false;
		placedConnect = c; connectAge = 0; return c;
	}

	/// <summary>The sequence shown last and its tick (outSeq), and the one the pose is blending out of, playing on (blendOutSeq).</summary>
	FaithSequence outSeq, blendOutSeq; float outTick, blendOutTick;

	/// <summary>The data's blend of the change of node going on (null: straight, the caller's ticks); the nodes shown last; what was shown last
	/// as one sequence (its tick, whether it repeats its last piece) and how much of the pose it was.</summary>
	string blendNote = "-";
	FaithBlend fadeBlend; bool blendLookup, blendOutLoops, outLoops, noRecord; string[] lastNodes = Array.Empty<string>(), blendFromNodes; float outW;
	public string BlendNote => fadeBlend is null ? $"straight {fadeLength / Tick:0}" : $"{fadeBlend.Name} ({fadeBlend})";

	void Change( int blendTicks )
	{
		// a second change before the first was ever shown: still out of what was shown last, which goes on playing under the blend
		if ( blendLookup && fade == 0 && from is not null && from.Weight > 0 ) { fadeLength = blendTicks * Tick; return; }
		SwanChange(); blendOutSeq = null;
		connectFading = connectAge <= 2; connectFrom = placedConnect; yawFading = connectFading; yawFrom = placedYaw;
		if ( pose is not null && pose.Weight > 0 )
		{
			bool settled = fade >= 1;   // a change in the middle of a blend: the mixture as it stands blends out (frozen; ours)
			from ??= new FaithPoseSum( pose.Move.Length ); from.Clear(); from.Add( pose, 1 ); fade = 0; fadeLength = blendTicks * Tick;
			// the pose left goes on playing under the blend where it was wholly one sequence (ANT runs both controllers: FaithBlend)
			if ( settled && outSeq is not null && outW >= 0.99f ) { blendOutSeq = outSeq; blendOutTick = outTick; blendOutLoops = outLoops; }
			// the data's blend for this change of node (StateFlowTransitionAsset OverrideBlend, else the window's), once the node entered is known
			fadeBlend = null; blendLookup = true; blendFromNodes = lastNodes;
		}
		else fade = 1;
		steadyFrom = steadyShown; // SteadyCam is a layer of the Locomotion node: it comes and goes with the node's blend
	}
	float steadyFrom, steadyShown;

	void ShowClip( string name, bool loops, string next, int blendTicks )
	{
		Change( blendTicks ); shows = Shows.Clip; clip = name; clipLoops = loops; then = next; clipTime = 0; node = -1;
	}

	/// <summary>
	/// Which locomotion node by the stick's direction from her look (Input.FaithLocoDir: eight sectors, forward; forward-left or left;
	/// forward-right or right; any back), or the stand when she neither moves nor is told to.
	/// </summary>
	int NodeFor( Vector3 stickLocal, float speed )
	{
		if ( stickLocal.Length < 0.1f ) return speed < 0.1f ? -1 : Math.Max( node, 0 ); // the pre-query kernel's dead zone: LeftStickMagnitude < 0.1
		float r = MathF.Atan2( stickLocal.y, stickLocal.x ) * 180 / MathF.PI; // right positive, 0 = ahead
		float a = MathF.Abs( r );
		if ( a < 22.5f ) return 0; if ( a > 112.5f ) return 3; return r < 0 ? 1 : 2;
	}

	void Pose()
	{
		if ( !FaithPoses.Ready || FaithPoses.Bones is null ) return;
		var m = Animated.SceneModel; if ( m is null || !m.IsValid() || Animated.Model is null ) return;
		int bones = FaithPoses.Bones.Length;
		EnsureBones();
		float dt = Time.Delta;
		// what she does: in the air the clip the jump or fall chose; on her floor the stand or a locomotion node
		var flat = velocity with { z = 0 }; float speed = flat.Length;
		var look = Rotation.FromYaw( Controller.EyeAngles.yaw );
		var local = new Vector3( Vector3.Dot( flat, look.Forward ), Vector3.Dot( flat, look.Right ), 0 );
		if ( airborne ) standMirrored = false; // the Jump and Fall nodes' BoolGameStateTags: StandMirroredBool 0
		StandKernel();
		if ( shows == Shows.Sequence && seq is null )
		{
			// the sequence's FloatGameStateTag lets go of Character.Weight.CameraAim as the blend out of its node goes on, not at once
			shownYawFrom = lastShownYaw;   // her body turns from the sequence's way to her look over the blend out (ShownBodyYaw)
			var leaving = outSeq; float leavingTick = outTick;
			aimLeaving = cameraAim; aimFading = true; Change( seqOutBlend >= 0 ? (int)MathF.Round( seqOutBlend ) : held.Move.Length > 0.01f ? 15 : 10 ); seqOutBlend = -1; shows = Shows.Stand;
			blendOutSeq = leaving; blendOutTick = leavingTick; blendOutLoops = false;   // it plays on under the blend (below)
		}
		if ( !airborne && shows != Shows.Sequence && shows != Shows.Dash && shows != Shows.Slip && ducks != Ducks.None )
		{
			if ( ducks == Ducks.Slide ) shows = Shows.Slide;
			else if ( shows != Shows.Crouch ) { shows = Shows.Crouch; StartNode( 4, local, speed ); }
		}
		else if ( !airborne && shows != Shows.Sequence && shows != Shows.Dash && shows != Shows.Slip )
		{
			if ( shows is Shows.Slide or Shows.Crouch ) { shows = Shows.Stand; node = -1; }
			var move = held.Move; var stick = new Vector3( move.x, -move.y, 0 );
			int want = NodeFor( stick, speed );
			if ( shows is Shows.Clip or Shows.Air ) { Change( 10 ); shows = want < 0 ? Shows.Stand : Shows.Loco; node = want; if ( want >= 0 ) StartNode( want, local, speed ); }
			else if ( want < 0 && shows != Shows.Stand ) { Change( 18 ); shows = Shows.Stand; node = -1; }
			else if ( want >= 0 && (shows != Shows.Loco || want != node) ) { Change( 18 ); shows = Shows.Loco; StartNode( want, local, speed ); }
		}

		target.Clear(); outSeq = null; outW = 0;
		{
			var nowNodes = GameNodesNow().ToArray();
			if ( blendLookup )
			{
				blendLookup = false; var leaving = blendOutSeq;
				if ( FaithBlends.Between( blendFromNodes, nowNodes, win => leaving?.WindowBlends.GetValueOrDefault( win ) ) is { Ticks: > 0 } fb ) { fadeBlend = fb; fadeLength = fb.Ticks * Tick; }
				blendNote = $"{string.Join( "/", blendFromNodes ?? Array.Empty<string>() )} > {string.Join( "/", nowNodes )}: {BlendNote}";
			}
			lastNodes = nowNodes;
		}
		switch ( shows )
		{
			case Shows.Stand:
				StandStep( dt );
				break;
			case Shows.Loco:
				Loco( local, speed, dt );
				break;
			case Shows.Slide:
				// Slide Start (CrouchSlideSeq, the middle of CrocuhSlideBlendSpace), then the Slide node's CrouchSlideEndSeq over and over
				var start = FaithPoses.Sequence( "CrouchSlideSeq" );
				float slideShown = Shown( slideTick );
				if ( start is not null && slideShown < start.Ticks ) AddSequence( start, slideShown, 1 );
				else if ( FaithPoses.Sequence( "CrouchSlideEndSeq" ) is { } loop ) AddSequence( loop, (slideShown - (start?.Ticks ?? 0)) % MathF.Max( loop.Ticks, 1 ), 1 );
				break;
			case Shows.Crouch:
				if ( slideToCrouchTick >= 0 && FaithPoses.Sequence( "CrouchSlideToCrouchSeq" ) is { } stcSeq ) AddSequence( stcSeq, MathF.Min( slideToCrouchTick, stcSeq.Ticks ), 1 );
				else Loco( local, speed, dt );
				break;
			case Shows.Slip:
				SlipPose( dt );
				break;
			case Shows.Dash:
				// the speed run: ShiftFwdRunLayer's master, Shift_Forward_SyncPoint_Blend_Space (its lean and camera-only layers are not built); the
				// sideways dashes: their blend item at Input.MagnitudeLeftRight +-1 (keyboard), in step with the sequence; else the sequence
				if ( dashing == Dashes.ForwardSpeed && FaithPoses.Space( FaithPoses.DashSpaces[0] ) is { } dsp ) Loco( local, speed, dt, dsp );
				else if ( dashing is Dashes.Left or Dashes.Right && dashSeq is not null && FaithPoses.Get( dashing == Dashes.Left ? "Shift_Run_Left_H90" : "Shift_Run_Right_H90" ) is { } side )
					target.Add( side, Math.Clamp( Shown( dashTick ) / MathF.Max( dashSeq.Ticks, 1 ), 0, 1 ) * side.Length, false, 1 );
				else if ( dashSeq is not null ) AddSequence( dashSeq, MathF.Min( Shown( dashTick ), dashSeq.Ticks ), 1 );
				break;
			case Shows.Air:
				airTick += dt * 60;
				bool falling = arc is not null && arc.Up + arc.Gravity * arc.Time < 0, deadly = (jumpStartZ - WorldPosition.z) / Metre > 10;
				// RollPrepareSeq (Movement.LandPrepareFloat) is a layer of the Fall, Jump, Springboard and JumpFromSplineOrHang nodes only (their
				// LayersControllers, anim_faith_flows 127 / 299 / 336 / 546): the CrouchJump node plays its chooser alone (2026-12-22: with Ctrl held from
				// the crouch the dive took the prepare pose, and the landing snapped to the roll's clip at tick 30: the view flipped half a turn)
				bool prepareLayer = !(airSeq is not null && ReferenceEquals( airSeq, crouchJumpOn ));
				float want = falling && held.Duck && !deadly && prepareLayer ? 1 : 0;
				landPrepare = want > landPrepare ? MathF.Min( want, landPrepare + 2 * dt ) : MathF.Max( want, landPrepare - 2 * dt );
				prepareTick = landPrepare > 0 ? prepareTick + dt * 60 : 0;
				float rest = 1 - landPrepare;
				if ( deathFall > 0 )
				{
					deathTick += dt * 60;
					var dl = FaithPoses.Line( "FallToDeathBlendspace" );
					if ( deathFall == 1 && deathTick >= (FaithPoses.Sequence( "FallToDeathFwdSeq" )?.Ticks ?? 150) ) { deathFall = 2; deathTick = 0; Change( 20 ); }
					if ( deathFall == 1 && dl is not null ) { var dw = dl.Weights( fallX ); for ( int i = 0; i < dw.Length; i++ ) if ( dw[i] > 0 ) AddSequence( FaithPoses.Sequence( dl.Sequence[i] ), deathTick, dw[i] ); }
					else if ( FaithPoses.Sequence( "FallToDeathFwdLoopSeq" ) is { } dlq ) AddSequence( dlq, deathTick % MathF.Max( dlq.Ticks, 1 ), 1 );
				}
				else if ( airSeq is not null ) AddSequence( airSeq, airTick, rest, loopLast: true );
				else if ( falls && fallSeq is not null ) AddSequence( fallSeq, airTick, rest, loopLast: true );
				else if ( falls && FaithPoses.Line( "FallBlendSpace" ) is { } fl )
				{
					var fw = fl.Weights( fallX ); for ( int i = 0; i < fw.Length; i++ ) if ( fw[i] > 0 ) AddSequence( FaithPoses.Sequence( fl.Sequence[i] ), airTick, fw[i] * rest, loopLast: true );
				}
				if ( landPrepare > 0 && FaithPoses.Sequence( "RollPrepareSeq" ) is { } prep )
				{
					if ( airSeq is not null )
					{
						// the Jump node: RollPrepareSeq at PrepareRollPhase. TicksToLand is caught when the roll is first prepared (in the air,
						// falling, Ctrl held, not deadly) and held while it is; the phase runs 1 - now/caught towards the landing, and when that
						// would go back it eases off by 2 a second
						float toLand = TicksToLand();
						if ( want <= 0 || prepareTicksToLand <= 0 ) prepareTicksToLand = toLand;
						float goal = prepareTicksToLand > 0 ? 1 - toLand / prepareTicksToLand : 0;
						preparePhase = goal < preparePhase ? MathF.Max( preparePhase - 2 * dt, 0 ) : Math.Clamp( goal, 0, 1 );
						AddSequence( prep, preparePhase * prep.Ticks, landPrepare );
					}
					else AddSequence( prep, MathF.Min( prepareTick, prep.Ticks ), landPrepare ); // the Fall node plays it from when it began
				}
				break;
			case Shows.Hang:
				// the hang idle at its look phase (HangIdleRight/LeftFloat of kernel 9b6a0800), the rest by their own clock
				// a side switch: HangIdleSwitchRightToLeft / LeftToRight_BlendSpace, its clips by the look (0/360 Switch00, 45/315 Switch45, 225
				// Switch135) at the master sequence's tick
				if ( hangSwitching && FaithPoses.Line( hangLeft ? "HangIdleSwitchRightToLeft_BlendSpace" : "HangIdleSwitchLeftToRight_BlendSpace" ) is { } sl )
				{
					var sw = sl.Weights( hangLookNow ); float swTick = MathF.Min( Shown( hangTick ), hangSeq?.Ticks ?? 0 ) * 0.5f;
					for ( int i = 0; i < sw.Length; i++ ) if ( sw[i] > 0 && FaithPoses.Get( sl.Sequence[i] ) is { } swc ) target.Add( swc, MathF.Min( swTick, swc.Frames.Length - 1 ) / swc.Rate, false, sw[i] );
				}
				else if ( hang is Hangs.ClimbUp or Hangs.ClimbDown or Hangs.CornerIn ) { foreach ( var (cs, ct, cw) in ClimbItems() ) AddSequence( cs, ct, cw ); }
				else if ( hang == Hangs.CornerOut ) { foreach ( var (cc, ctime, cw) in CornerClips() ) target.Add( cc, ctime, false, cw ); }
				else if ( hang == Hangs.Idle && !hangSwitching && HangIdleClips() is { Length: > 0 } idleClips ) { foreach ( var (ic, it, iw) in idleClips ) target.Add( ic, it, false, iw ); }
				else if ( hangSeq is not null ) AddSequence( hangSeq, HangShownTick(), 1 );
				break;
			case Shows.Vault:
			AddSequence( vault, Shown( vaultTick ), 1 );
			break;
			case Shows.Rail:
			RailPose();
			break;
			case Shows.Bar:
				BarPose();
				break;
			case Shows.Zip:
				if ( zip != Zips.None ) ZipPose();
				break;
			case Shows.Corner:
				if ( around is not null ) AddSequence( around, MathF.Min( Shown( aroundTick ), around.Ticks ), 1 );
				break;
			case Shows.Wall:
				AddSequence( wallSeq, Shown( wallTick ), 1 );
				break;
			case Shows.Sequence:
				float seqShown = Shown( seqTick );
				if ( seq is not null ) { AddCuts( seq, seqShown, 1 ); outSeq = seq; outTick = seqShown; }
				break;
			case Shows.Clip:
				var c = FaithPoses.Get( clip ); clipTime += dt;
				if ( c is not null && !clipLoops && then is not null && clipTime >= c.Length ) { clip = then; then = null; clipLoops = true; clipTime = 0; c = FaithPoses.Get( clip ); }
				if ( c is not null ) target.Add( c, clipTime, clipLoops, 1 );
				break;
		}
		if ( target.Weight <= 0 ) return;
		pose.Clear();
		// out of a sequence the pose it leaves goes on playing under the blend (ANT blends two running controllers; the blend assets are AccelBlend /
		// TimeScaleBlend / BlendCurve): a frozen last pose was turned the short way to the next - out of the slide's roll-out at CrouchOut (tick 50,
		// on her back) into the crouch walk that was backwards, a backflip (user 2026-12-22). Ours: it plays on at its own rate, but not past its
		// EndBranch (where the data ends its motion: CrouchJumpStillSeq's clip starts another hop after 63 - feet 0.24 m in the floor)
		if ( fade < 1 && blendOutSeq is not null && from is not null )
		{
			float stopAt = blendOutLoops ? float.MaxValue : blendOutSeq.Branches.Where( w => w.What == "EndBranch" ).Select( w => w.From ).DefaultIfEmpty( blendOutSeq.Ticks ).Min();
			blendOutTick = MathF.Max( blendOutTick, MathF.Min( blendOutTick + dt * 60, stopAt ) ); var keep = target; target = from; from.Clear(); noRecord = true; AddSequence( blendOutSeq, blendOutTick, 1, blendOutLoops ); noRecord = false; target = keep;
			if ( from.Weight <= 0 ) blendOutSeq = null;
		}
		if ( fade >= 1 ) blendOutSeq = null;
		if ( fade < 1 && from is not null && from.Weight > 0 ) { fade = MathF.Min( 1, fade + (fadeLength > 0 ? dt / fadeLength : 1) ); float wIn = fadeBlend?.In( fade ) ?? fade; pose.Add( from, 1 - wIn ); pose.Add( target, wIn ); }
		else { fade = 1; pose.Add( target, 1 ); }

		// bone by bone into the model, each on its parent, and onto her bones
		var parents = FaithPoses.Parents;
		float impulse = Impulse( dt ); landImpactShown = impulse; var dip = CameraDip( impulse, MathF.Atan2( local.y, local.x ), dt );
		// SteadyCam (LocomotionStateflowLayers: ClipController "None" weighted by SteadyCamFloat = ComputePercentage(0.75, 1, MovingSpeedXZ),
		// mask OnlyCameraRotation = the camera joints' rotation only): while she runs the camera joint takes the None clip's rotation (none),
		// so the run clips' camera sway does not reach the view; its bob (position) stays
		float steadyGoal = shows == Shows.Loco && !EarlySway ? Math.Clamp( (speed - 0.75f) / 0.25f, 0, 1 ) : 0;
		// blended in and out with the pose (the Loco node's layer; it snapped the camera level at the end of a roll, user 2026-12-20)
		float steady = steadyShown = fade < 1 ? steadyFrom + (steadyGoal - steadyFrom) * fade : steadyGoal;
		if ( shows == Shows.Sequence && seq is not null ) { cameraAim = seq.CameraAimAt( Shown( seqTick ) ) ?? 1; aimFading = false; }
		else if ( aimFading && fade < 1 ) cameraAim = aimLeaving + (1 - aimLeaving) * fade;
		else { cameraAim = 1; aimFading = false; }
		SwanStep( dt, held.Move.Length > 0.01f );
		if ( locals is null || locals.Length != bones ) locals = new Transform[bones];
		// the idle's additive layer (in the movement layer, so under the landing dip and the swan neck), with the pose's fade
		var idleAdd = IdleAdditive( dt ); float idleAddW = idleAdd is null ? 0 : fade;
		// Faith.Stand's Idle node (NewLocoStandLayer): its two looping additives over the stand pose, in and out with the pose's own blend
		bool standIdle = shows == Shows.Stand && inStand && standTurn == 0;
		if ( standIdle != standAddIdle ) { standAddFrom = standAddShown; standAddIdle = standIdle; }
		standAddShown = standAddFrom + ((standIdle ? 1 : 0) - standAddFrom) * Math.Clamp( fade, 0, 1 ); standAddTime += dt;
		var standAdds = standAddShown > 1e-4f ? FaithAdditive.Stand : null;
		ShakeStep( dt ); var shake = shakeShown > 1e-4f ? FaithAdditive.Shake : null; float shakeAt = shake is null ? 0 : MathF.Min( shakeTime, (shake.Clip.Frames - 1) / shake.Clip.Rate - 1e-4f );
		var switchLayer = SwitchLayer();   // a switch on a ladder or pipe: its masked layer 1 (CatalystFaith.Rails.cs)
		for ( int b = 0; b < bones; b++ )
		{
			var l = pose.Local( b ); int up = parents[b];
			if ( switchLayer is { } sl ) { var lm = sl.Pose.Local( b ); float wr = sl.W * sl.Mask.Rot[b], wp = sl.W * sl.Mask.Pos[b]; if ( wr > 0 || wp > 0 ) l = new Transform( Vector3.Lerp( l.Position, lm.Position, wp ), Rotation.Slerp( l.Rotation, lm.Rotation, wr ) ); }
			if ( idleAdd is { } ia ) l = LayAdditive( l, b, ia, addTime, idleAddW );
			if ( standAdds is not null ) foreach ( var sa in standAdds ) l = LayPlain( l, b, sa, standAddTime, standAddShown * sa.Weight );
			if ( shake is not null ) l = LayPlain( l, b, shake, shakeAt, shakeShown );
			if ( b == camera && steady > 0 ) l = l.WithRotation( Rotation.Slerp( l.Rotation, Rotation.Identity, steady ) );
			if ( b == camera && dip is { } d ) l = new Transform( l.Position + d.Position, l.Rotation * d.Rotation );
			l = SwanLaid( b, l ); // FaithMainLayer's StandSwanNeck after its landing additive (CatalystFaith.Neck.cs)
			locals[b] = l; model[b] = up >= 0 && up < b ? model[up].ToWorld( l ) : l;
		}
		// two rigs, as in the game: the third-person body (Animated + Parts) gets the feet (RigOpList3P_Faith: footplant + PIK_3p,
		// CatalystFaith.Feet.cs), the first-person one (View, and the camera) the hands (RigOpList1P: handplant + PIK, CatalystFaith.Hands.cs)
		FeetIk( dt ); LayerFeet( dt );
		HandsIk( dt );
		var third = modelFeet is not null && modelFeet.Length == bones ? modelFeet : model;
		for ( int b = 0; b < bones; b++ ) if ( boneOf[b] >= 0 ) m.SetBoneOverride( boneOf[b], third[b] );
		SendPose( third, HandsHold );   // to the other players (CatalystFaith.Network.cs)
		foreach ( var r in Parts.Concat( View ) )
		{
			if ( !r.IsValid() || r == Animated || !r.Enabled || r.Model is null || r.SceneModel is not { } pm || !pm.IsValid() ) continue;
			if ( !partBones.TryGetValue( r.Model, out var map ) ) partBones[r.Model] = map = FaithPoses.Bones.Select( n => r.Model.Bones.GetBone( n )?.Index ?? -1 ).ToArray();
			var src = View.Contains( r ) ? model : third;
			for ( int b = 0; b < bones; b++ ) if ( map[b] >= 0 ) pm.SetBoneOverride( map[b], src[b] );
		}
		// the player's own body in her pose (the Faith Controller (s&box player))
		if ( WearsPlayer && worn.IsValid() && worn.Model is { } cm && worn.SceneModel is { } wsm && wsm.IsValid() )
		{
			if ( retarget is null || retarget.Citizen != cm || retarget.Faith != Animated.Model ) retarget = FaithRetarget.Make( Animated.Model, cm );
			if ( retarget is not null )
			{
				// her pose by her model's bone indices (the mount's FaithPoses order mapped onto her model)
				var byModel = new Transform[Animated.Model.Bones.AllBones.Count()]; for ( int b = 0; b < bones; b++ ) if ( boneOf[b] >= 0 && boneOf[b] < byModel.Length ) byModel[boneOf[b]] = third[b];
				retarget.ArmsToHers = HandsHold;
				var cit = retarget.Pose( byModel, Animated.WorldTransform, worn.WorldTransform, wornPose );
				wornPose = cit;
				for ( int i = 0; i < cit.Length; i++ ) wsm.SetBoneOverride( i, cit[i] );
				// her first-person view: the hands always where hers are
				if ( !IsProxy && !(Controller?.ThirdPerson ?? false) ) { retarget.ArmsToHers = true; wornViewPose = retarget.Pose( byModel, Animated.WorldTransform, worn.WorldTransform, wornViewPose ); WornView( wornViewPose, cm ); }
				else WornView( cit, cm );
			}
		}
		SpringboardTrack( dt ); // her moves and speeds, for the springboard
		SoundsStep( dt ); // what she is heard doing (CatalystFaith.Sounds.cs)
	}

	void StartNode( int n, Vector3 local, float speed )
	{
		node = n; var space = FaithPoses.Space( FaithPoses.Nodes[n] ); if ( space is null ) return;
		sigX = Math.Clamp( MathF.Atan2( local.y, local.x ), space.XMin, space.XMax ); sigY = Math.Clamp( speed, space.YMin, space.YMax );
	}

	/// <summary>The node's blend space at her moving angle and speed, the signals limited per tick, the clips kept in step by their cycles.</summary>
	void Loco( Vector3 local, float speed, float dt, FaithBlendSpace over = null )
	{
		var space = over ?? (node >= 0 ? FaithPoses.Space( FaithPoses.Nodes[node] ) : null); if ( space is null ) return;
		float wantX = speed > 0.05f ? Math.Clamp( MathF.Atan2( local.y, local.x ), space.XMin, space.XMax ) : sigX;
		float wantY = Math.Clamp( speed, space.YMin, space.YMax );
		float ticks = dt / Tick;
		sigX += Math.Clamp( wantX - sigX, -space.XDec * ticks, space.XInc * ticks );
		sigY += Math.Clamp( wantY - sigY, -space.YDec * ticks, space.YInc * ticks );
		var w = space.Weights( sigX, sigY );
		// the blended length of one cycle; every clip is at the same point of its cycle
		float cycleLength = 0, total = 0;
		for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 0 && FaithPoses.Get( space.Clip[i] ) is { } c ) { cycleLength += w[i] * c.Length / space.Cycles[i]; total += w[i]; }
		if ( total <= 0 ) return; cycleLength /= total;
		cycle = (cycle + (cycleLength > 1e-3f ? dt / cycleLength : 0)) % space.CyclesToPlay;
		// StandMirroredBool from the master's BoolGameStateTags (UseMasterControllerForTags; Loco_Jog_Fwd: 1 over 0..11 and 25..28, 0 over 11..25),
		// the master at the same point of its cycles as the clips (INFERRED: as the clips' phase above)
		if ( space.MasterClip is { } mc && FaithPoses.MasterTags( mc ) is { } mt )
		{
			float mtick = (cycle % space.MasterCycles) / space.MasterCycles * mt.Ticks;
			foreach ( var b in mt.BoolSets ) if ( b.State == "StandMirroredBool" && mtick >= b.From && mtick < b.To ) standMirrored = b.Value;
		}
		for ( int i = 0; i < w.Length; i++ )
		{
			if ( w[i] <= 0 || FaithPoses.Get( space.Clip[i] ) is not { } c ) continue;
			int cycles = space.Cycles[i]; float at = (cycle % cycles) / cycles; // this clip's own phase: its cycles in turn
			target.Add( c, at * c.Length, true, w[i] );
		}
	}
}

/// <summary>
/// While the player is Faith, Q is hers (the quick turn, Catalyst's default), so Sandbox's spawn menu must not open on it (user, 2026-12-20).
/// The menu reads Q in its component update (SpawnMenuHost.OnUpdate, Input.Pressed / Input.Down "spawnmenu"); this clears it first, at the
/// start of the frame update, which s&box runs after the frame's fixed steps and before any component update (Scene.SharedTick). The clear
/// is for the frame's input only (Input.Clear, SetAction down = false): the previous-frame state it is pressed against is saved when the
/// frame's input is flipped, so held Q never reads as pressed to the menu, and Faith's movement step reads Q from its own fixed-step copy.
/// The menu's other key (C, the inspect menu) still opens it; putting Faith away gives Q back.
/// </summary>
[Alias( "Catalyst.CatalystFaithKeys" )]
public sealed class CatalystFaithKeys : GameObjectSystem<CatalystFaithKeys>
{
	public CatalystFaithKeys( Scene scene ) : base( scene ) => Listen( Stage.StartUpdate, -1000, Take, "CatalystFaithKeys" );

	void Take()
	{
		foreach ( var mode in Scene.GetAllComponents<CatalystFaithMode>() )
			// Q (spawnmenu: the quick turn) and mouse 3 (ToolMenu, Sandbox's Input.config: the light attack, Input.ComboOrFlowAttackX)
			if ( mode.IsValid() && mode.Enabled && !mode.IsProxy ) { Input.Clear( "spawnmenu" ); Input.Clear( "toolmenu" ); return; }
	}
}
