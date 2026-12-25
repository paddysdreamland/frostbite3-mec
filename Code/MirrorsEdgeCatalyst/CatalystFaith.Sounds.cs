using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysM = System.Numerics.Matrix4x4;
using SysV = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith's sounds, as the game makes them (mapped 2026-12-20: C:\FrostbitePort\reference\faith_map\sound\SOUND_MAP.md). The game's own logic
// prefab sound/logic/faith_movement_audio (with me_sound/character/faith_emotes and audioenvironmentraycast_pf inside it) runs here as data
// (Frostbite/LogicGraph.cs); the mount gives it what Faith's character would:
// - her animation game states by name (ReadAntGameState): speeds, floor, falling, running, sprinting, her current move ...;
// - her interface: her trajectory, head and hand transforms, health; and, as characters/faithcharacter wires its PamMovementImpactSound
//   entities, each impact as an event of the prefab with its HitTransform and its material;
// - the impacts: the MovementImpactTags of the sequence she plays, and the foot-plant scene op's own steps (FootPlantLeft / Right when a
//   foot stepFeet: the clip's foot channels under FootSpeedTagThreshold / FootHeightTagThreshold, at least 10 ticks apart, while
//   Character.EnableMovementEventTags is set - Locomotion, crouch, dashes, wall-runs; 0x142f4dc90);
// - the FbTags of that sequence (AntEvent entities: cloth, rolls, jumps, efforts); her CurrentMove's changes (PamMoveTracker);
// - her camera (PamCameraTransform), rays (RayCast: s&box traces, the hit's sound material), and faith_vo_mixer (her lines' peak).
// What it starts plays: each Sound entity as one live voice of its patch, told its events, given its parameters every frame, where its
// Transform says; each conversation's line as her voice (its Finished when it is over).
// Ours, said plainly: the impact's material is what a short ray from the bone down (a foot on a wall: across) hits, as for the NPCs (the
// game's impact entity code is not read); her moves are the mount's states standing for the game's nodes (their CurrentMove tags read);
// AngularSpeed is her body's turn in radians a second; a missed ray of the raycast prefab counts its full length; the VuMeter of her lines
// is their peak over the last 50 ms; a voice lives until its Stop, as the entity's patch does.
public sealed partial class CatalystFaithMode
{
	sealed class FaithImpact { public int Send, HitField, MaterialField; public string Bone; }
	sealed class Live
	{
		public LogicGraph.Node Node; public SoundGraph Patch; public SoundGraphVoice Voice; public SoundStream[] Streams; public SoundHandle[] Handles;
		public short[][] Made; public int Count; public Vector3 At; public float Quiet, Volume, Below; public readonly List<uint> Told = new(); public bool Ending, Started, Stopped, Again;
		/// <summary>For the tests: every event this voice was told, in order (at most 64).</summary>
		public readonly List<uint> Heard = new();
	}

	LogicGraph sounds; bool soundsTried; Dictionary<int, FaithImpact> impacts; SoundShelf soundShelf; readonly Random soundRandom = new();
	readonly Dictionary<LogicGraph.Node, Live> live = new(); Task soundJob;
	int soundMove = -1; FaithSequence markSeq; float markTick; readonly (bool Down, float Since)[] stepFeet = { (true, 0), (true, 0) };
	/// <summary>What each PamMovementImpactSound entity (hands, feet, doors: one each) last gave out, by its fields into the prefab: where it hit, and on what.</summary>
	readonly Dictionary<int, SysM> impactAt = new(); readonly Dictionary<int, float> impactOn = new();
	float bodyYawWas = float.NaN, angularSpeed, verticalSpeed, heightWas = float.NaN;
	FrostbiteOneShots.Shot speaking; LogicGraph.Node speakingFor; float voPeak, voMix;
	static readonly int Trajectory = -1332206377, HeadTransform = Hash( "HeadTransform" ), LeftHandId = Hash( "LeftHand" ), RightHandId = Hash( "RightHand" ),
		HealthNormalized = Hash( "HealthNormalized" ), TransformField = Hash( "Transform" ), HitTransformField = Hash( "HitTransform" ), ImpactMaterial = -714739424;
	const uint VoMixerOut = 2815630693;
	/// <summary>mec_faith_sounds_log: what Faith's sound logic does (events, sounds, lines) to the console.</summary>
	[ConVar( "mec_faith_sounds_log" )] public static bool SoundsLog { get; set; }

	static int Hash( string name ) { uint h = 5381; foreach ( var c in name ) h = (h * 33) ^ (byte)c; return (int)h; }
	static SysV Gm( Vector3 v ) => new SysV( v.y, v.z, v.x ) / Metre;
	static SysV Gd( Vector3 v ) => new SysV( v.y, v.z, v.x );
	static SysM Gf( Transform t )
	{
		var r = t.Rotation; SysV l = Gd( r.Left ), u = Gd( r.Up ), f = Gd( r.Forward ), p = Gm( t.Position );
		return new SysM( l.X, l.Y, l.Z, 0, u.X, u.Y, u.Z, 0, f.X, f.Y, f.Z, 0, p.X, p.Y, p.Z, 1 );
	}

	/// <summary>The graph, once her poses and the game's files are there.</summary>
	bool SoundsReady()
	{
		if ( sounds is not null ) return true; if ( soundsTried || !FaithPoses.Ready || FaithPoses.StateNames is null ) return false; soundsTried = true;
		if ( Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) is not CatalystMount { Frostbite: { } fs } ) return false;
		try
		{
			var g = LogicGraph.Load( fs, "sound/logic/faith_movement_audio", SysM.Identity );
			if ( g.Top is null ) return false;
			impacts = ReadImpacts( fs ); soundShelf = new( fs, Background.Run );
			g.AntName = id => FaithPoses.StateNames?.GetValueOrDefault( id ); g.AntState = SoundState; g.Given = SoundGiven; g.Mixed = SoundMixer; g.CameraAt = () => Scene.Camera is { } cam ? Gf( cam.WorldTransform ) : null;
			g.Cast = SoundRay; g.Sounded = Sounded; g.Spoke = Spoke; var materials = ((CatalystMount)Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent )).PhysicsMaterials; g.MaterialOf = n => materials?.All.GetValueOrDefault( n );
			g.Heard = s => { if ( SoundsLog ) Log.Info( $"Faith sounds: {s}" ); };
			sounds = g; g.Start();   // its start already plays (the breathing): the handlers use it
			if ( SoundsLog ) Log.Info( $"Faith sounds: {g.Nodes.Count} nodes, {impacts.Count} impacts" );
		}
		catch ( Exception e ) { sounds = null; Log.Warning( $"Faith: sounds not set up: {e}" ); }
		return sounds is not null;
	}

	/// <summary>
	/// characters/faithcharacter: each PamMovementImpactSound entity's impacts (ImpactId -> its EventHash, ClosestBone) as the events of
	/// faith_movement_audio they are wired to, and the prefab fields its HitTransform and its material go to.
	/// </summary>
	static Dictionary<int, FaithImpact> ReadImpacts( FrostbiteFileSystem fs )
	{
		var map = new Dictionary<int, FaithImpact>(); if ( fs.ReadEbx( "characters/faithcharacter" ) is not { Root: { } root } p ) return map;
		string Named( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		static int Id( object v ) => v is EbxObject o ? Id( o["Id"] ) : v is null ? 0 : unchecked( (int)Convert.ToInt64( v ) );
		var audio = p.Objects.FirstOrDefault( o => o?.Type == "LogicPrefabReferenceObjectData" && Named( o["Blueprint"] ) == "sound/logic/faith_movement_audio" ); if ( audio is null ) return map;
		var events = root.List( "EventConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), Out: Id( c["SourceEvent"] ), To: p.Resolve( c["Target"] ), In: Id( c["TargetEvent"] )) ).ToList();
		var fields = root.List( "PropertyConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), Out: Id( c["SourceFieldId"] ), To: p.Resolve( c["Target"] ), In: Id( c["TargetFieldId"] )) ).ToList();
		foreach ( var e in p.Objects.Where( o => o?.Type == "PamMovementImpactSoundEntityData" ) )
		{
			int material = fields.FirstOrDefault( x => x.From == e && x.To == audio && x.Out == ImpactMaterial ).In;
			int hit = fields.FirstOrDefault( x => x.From == e && x.To == audio && x.Out == HitTransformField ).In;
			foreach ( var d in e.List( "SoundDatas" ).OfType<EbxObject>() )
			{
				int send = events.FirstOrDefault( x => x.From == e && x.To == audio && x.Out == Id( d["EventHash"] ) ).In; if ( send == 0 ) continue;
				map[Id( d["ImpactId"] )] = new FaithImpact { Send = send, Bone = d["ClosestBone"]?.ToString(), HitField = hit, MaterialField = material };
			}
		}
		return map;
	}

	/// <summary>A bone's world transform as her (third-person) pose has it.</summary>
	Transform? BoneWorld( string name )
	{
		if ( model is null || !Body.IsValid() || name is null ) return null; int i = Array.IndexOf( FaithPoses.Bones ?? [], name ); if ( i < 0 || i >= model.Length ) return null;
		var src = modelFeet is not null && modelFeet.Length == model.Length ? modelFeet : model; return Body.WorldTransform.ToWorld( src[i] );
	}

	/// <summary>Her animation game states, as the sound logic reads them.</summary>
	object SoundState( string name )
	{
		// her own velocity (the mode's drivers, m/s; the controller's is not hers) and how fast she rises or falls (measured)
		float flat = velocity.WithZ( 0 ).Length; var v = new Vector3( velocity.x, velocity.y, verticalSpeed );
		return name switch
		{
			"Character.MovingSpeedXZ" => flat,
			// on a ladder or pipe too: its slide-down patches ask for it (< 0, < 0.2); there the step's own, which stands still when she does
			"Character.FallingSpeed" => shows == Shows.Rail ? velocity.z : airborne ? v.z : 0f,
			"Character.AngularSpeed" => angularSpeed,
			"MovementSystem.HasFloor" => !airborne,
			"Character.Falling" => airborne && v.z < 0,
			"Character.IsRunning" => flat > 4,
			"Character.IsSprinting" => flat > 6,   // kernel a0350800 #256: MovingSpeedXZ > 6 (until 2026-12-22 the INPUT's IsSprinting - any key without Shift - so every step, climb and crouch walk layered the footplant patch's run bass sweetener)
			"Movement.IsInJumpState" => airborne && !falls,
			"MovementSystem.HasJumpLedge" => false,
			"MovementSystem.DeathLandingHeight" => airborne && (jumpStartZ - WorldPosition.z) / Metre > 10,
			"Character.Landing.Impact" => landImpactShown,
			"Movement.LandPrepareFloat" => 0f,
			"Input.LeftStickMagnitude" => Math.Clamp( held.Move.Length, 0, 1 ),
			"Input.GamePad.RightStickMagnitude" => 0f,
			"MovementSystem.HangFree" => hangFree,
			"Character.AgainstWallMode" => 0,
			"Character.AgainstWallMode_None" => true,
			// 0 none, 1 pipe, 2 zipline, 3 bar, 4 ladder: which hands and feet sound, the landings on them, the slides down (0 until 2026-12-25)
			"SplineSystem.Active.Type" => shows == Shows.Rail && railLine is not null ? railLine.Pipe ? 1 : 4 : shows == Shows.Bar ? 3 : shows == Shows.Zip ? 2 : 0,
			"Magrope.Closest.Type" => 0,
			"Magrope.Closest.Position" => SysV.Zero,
			"Character.TrajectoryPosition" => Gm( WorldPosition ),
			"FutureDamage.IsFatalAttack" => false,
			_ when name.StartsWith( "MovementSystem.CurrentMove_" ) => soundMove == MoveNumber( name["MovementSystem.CurrentMove_".Length..] ),
			_ => null,
		};
	}

	/// <summary>The values of MovementSystem.CurrentMove (the kernel's enumeration).</summary>
	static int MoveNumber( string move ) => move switch
	{
		"Walk" => 1, "Jump" => 2, "Vault" => 3, "WallClimb" => 4, "Grab" => 5, "Slide" => 6, "Coil" => 7, "Wallrun" => 8, "IntoGrab" => 9, "MagropePullDown" => 10,
		"Pipe" => 11, "BalanceWalk" => 12, "Swing" => 13, "BalanceTurned" => 14, "StandIdle" => 15, "SkillRoll" => 16, "UncontrolledSlide" => 17, "Hang" => 18, "Crouch" => 19,
		"MeleeFlowAttack" => 20, "SwingAround" => 21, "Springboard" => 22, "MagropePullUp" => 23, "HeavyLanding" => 24, "MagropeSwing" => 25, "MeleeMoveAttack" => 26,
		"MeleeComboAttack" => 27, "StopAtLedge" => 28, "Zipline" => 29, "Dash" => 30, "DoorBarge" => 31, _ => -1,
	};

	/// <summary>The top prefab's interface: what characters/faithcharacter hands it.</summary>
	object SoundGiven( int field )
	{
		if ( field == Trajectory ) return Body.IsValid() ? Gf( Body.WorldTransform ) : Gf( WorldTransform );
		if ( field == HeadTransform ) return BoneWorld( "Head" ) is { } h ? Gf( h ) : null;
		if ( field == LeftHandId ) return BoneWorld( "LeftHand" ) is { } l ? Gf( l ) : null;
		if ( field == RightHandId ) return BoneWorld( "RightHand" ) is { } r ? Gf( r ) : null;
		if ( field == HealthNormalized ) return 1f;
		if ( impacts is not null ) foreach ( var i in impacts.Values ) { if ( field == i.HitField ) return impactAt.GetValueOrDefault( field, SysM.Identity ); if ( field == i.MaterialField ) return impactOn.GetValueOrDefault( field ); }
		return null;
	}

	object SoundMixer( LogicGraph.Node node, int field ) => sounds?.NameOf( node.Data["Mixer"] ) == "me_sound/mixers/faith_vo_mixer" && unchecked( (uint)field ) == VoMixerOut ? voMix : null;

	LogicGraph.RayHit? SoundRay( SysV from, SysV to )
	{
		var a = MeshSetModelLoader.ToSbox( from ) * Metre; var b = MeshSetModelLoader.ToSbox( to ) * Metre;
		var tr = Scene.Trace.Ray( a, b ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "npc", "player", "ragdoll", "debris", CatalystLevel.Invisible ).Run();
		if ( !tr.Hit ) return null;
		// two numbers: the physics material (how much it throws back) and its sound material (until 2026-12-25 the second was looked up as if it were
		// the first: concrete, 61, came out as carpet, whose slide is me_zipline_03)
		return new LogicGraph.RayHit( tr.Distance / Metre, SurfaceLoader.Material( tr.Surface ), Gm( tr.HitPosition ), Gd( tr.Normal ), SurfaceLoader.Number( tr.Surface ) );
	}

	/// <summary>The last impact: which bone, where its ray hit and the material (for the test course's record).</summary>
	string impactNote = "-", contactKind = "";

	/// <summary>
	/// A hand's contact for an impact: in a vault or heave the plain-ledge probe (HandProbe) on its ledge, the face's normal against the way she
	/// goes over; while hanging the hand's plant. Null for other bones and moments.
	/// </summary>
	(SysV Point, SysV Normal)? HandContact( string bone, Vector3 at )
	{
		if ( bone is null || !bone.Contains( "Hand" ) ) return null; int side = bone.StartsWith( "Left" ) ? 0 : 1;
		if ( hang != Hangs.None && plants[side].Counter > 0 && hangN.Length > 1e-4f ) { contactKind = " plant"; } if ( contactKind == " plant" ) return (plants[side].Contact, SysV.Normalize( D2G( hangN.WithZ( 0 ).Normal ) ));
		if ( shows != Shows.Vault || vault is null ) return null;
		var n = SysV.Normalize( D2G( -Rotation.FromYaw( vaultYaw ).Forward ) );
		var (point, normal, _) = HandProbe( W2G( vaultL ), n, W2G( at ) );
		if ( normal.LengthSquared() > 1e-8f ) normal = SysV.Normalize( normal ); else normal = n;
		// the game's contact is the NEAREST point of what the hand touches, with that point's own normal (on top of a ledge: up). Ours: the
		// body is the one a ray from the hand into the probe's corner meets; its nearest point to the hand (PhysicsBody.FindClosestPoint), else
		// the corner itself, seen from the hand
		var h = W2G( at ); var inside = point - normal * 0.02f - SysV.UnitY * 0.02f;
		var tr = Scene.Trace.Ray( at, G2W( inside ) ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "npc", "player", "ragdoll", "debris", CatalystLevel.Invisible ).Run();
		if ( tr.Hit && tr.Body is { } body && body.IsValid() )
		{
			var c = W2G( body.FindClosestPoint( at ) ); var d = h - c; float dl = d.Length();
			if ( dl > 1e-3f && dl <= (h - point).Length() + 0.05f ) { contactKind = " nearest"; return (c, d / dl); }
		}
		var dc = h - point; float dcl = dc.Length(); contactKind = " corner";
		return (point, dcl > 1e-3f ? dc / dcl : normal);
	}

	/// <summary>An impact of hers (a MovementImpactTag's ImpactId): its event into the prefab, with where it hit and on what.</summary>
	void Impact( int id )
	{
		if ( sounds is null || impacts is null || !impacts.TryGetValue( id, out var i ) ) return;
		var bone = BoneWorld( i.Bone ) ?? WorldTransform; var at = bone.Position;
		var from = at + Vector3.Up * 0.3f * Metre; var to = at - Vector3.Up * 0.6f * Metre;
		if ( i.Bone is not null && (i.Bone.Contains( "Foot" ) || i.Bone.Contains( "Hand" )) && hang != Hangs.None ) { var ahead = WorldRotation.Forward; from = at - ahead * 0.3f * Metre; to = at + ahead * 0.5f * Metre; }
		// the game (0x143924ce0 -> 0x1439ae870): the bone's nearest physics contact, and a ray from the impact point to 1 cm past it gives the
		// surface (else DefaultSoundMaterialId). A hand's contact: on a vault or heave where its handplant probe puts it on the ledge, while
		// hanging its plant's contact (the mount runs the hands' plants only while hanging; ours: the probe asked at the impact itself)
		if ( i.Bone is not null && (i.Bone.Contains( "Foot" ) || i.Bone.Contains( "Hand" )) && shows == Shows.Rail && railLine is not null ) { var ahead = -railLine.Normal; from = at - ahead * 0.3f * Metre; to = at + ahead * 0.5f * Metre; }
		contactKind = ""; if ( HandContact( i.Bone, at ) is { } hc ) { from = at; to = G2W( hc.Point - hc.Normal * 0.01f ); }
		var tr = Scene.Trace.Ray( from, to ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "npc", "player", "ragdoll", "debris", CatalystLevel.Invisible ).Run();
		float lastMaterial = tr.Hit ? SurfaceLoader.Number( tr.Surface ) : 0; impactOn[i.MaterialField] = lastMaterial; impactNote = $"{i.Bone}{contactKind} {(tr.Hit ? $"z {tr.HitPosition.z / Metre:0.00} on {lastMaterial}" : "nothing")}"; impactAt[i.HitField] = Gf( new Transform( tr.Hit ? tr.HitPosition : at, bone.Rotation ) );
		if ( SoundsLog ) Log.Info( $"Faith sounds: impact {id} ({i.Bone}) material {lastMaterial} -> event {i.Send}" );
		sounds.Send( i.Send );
	}

	/// <summary>The sequence she plays now and its tick, for its marks.</summary>
	(FaithSequence Seq, float Tick) Playing() => shows switch
	{
		Shows.Sequence => (seq, seqTick), Shows.Dash => (dashSeq, dashTick), Shows.Vault => (vault, vaultTick), Shows.Wall => (wallSeq, wallTick), Shows.Hang => (hangSeq, hangTick), Shows.Air => (airSeq ?? fallSeq, airTick), Shows.Zip => (zipSeq, zipTick), Shows.Rail => (railSeq, railTick), Shows.Corner => (around, aroundTick),
		// the uncontrolled slide: its start and end by themselves, the blend space by its master, over and over
		Shows.Slip => slip == Slips.Slide && FaithPoses.Line( FaithPoses.SlipLines[0] )?.Master is { } sm && FaithPoses.Sequence( sm ) is { } sq ? (sq, slipTick % MathF.Max( sq.Ticks, 1 )) : (slipSeq, slipTick),
		Shows.Bar => BarPlaying(),
		_ => (null, 0),
	};

	/// <summary>
	/// Whose marks sound now: besides what Playing knows the slide (its start, then its end over and over), the ways into and out of the crouch, and
	/// the crouch walk, whose blend space takes the tags of its master alone (UseMasterControllerForTags: CrouchFwdSeq, a hand every half cycle,
	/// whichever way she goes). None of these had sounded until 2026-12-25.
	/// </summary>
	(FaithSequence Seq, float Tick) Marking()
	{
		bool walks = held.Move.Length > 0.01f;
		switch ( shows )
		{
			case Shows.Slide:
				var start = FaithPoses.Sequence( "CrouchSlideSeq" ); if ( start is not null && slideTick < start.Ticks ) return (start, slideTick);
				return FaithPoses.Sequence( "CrouchSlideEndSeq" ) is { } loop ? (loop, (slideTick - (start?.Ticks ?? 0)) % MathF.Max( loop.Ticks, 1 )) : (null, 0);
			case Shows.Crouch when slideToCrouchTick >= 0: return (FaithPoses.Sequence( "CrouchSlideToCrouchSeq" ), slideToCrouchTick);
			case Shows.Crouch when !walks: return stoopTick >= 0 ? (FaithPoses.Sequence( "StandToCrouchSeq" ), stoopTick) : (null, 0);
			case Shows.Stand when riseTick >= 0: return (FaithPoses.Sequence( "CrouchToStandSeq" ), riseTick);
			case Shows.Crouch or Shows.Loco when node >= 0 && FaithPoses.Space( FaithPoses.Nodes[node] ) is { Master: { } master } space && FaithPoses.Sequence( master ) is { } m:
				return (m, cycle % space.MasterCycles / space.MasterCycles * m.Ticks);
			default: return Playing();
		}
	}

	/// <summary>Her move for the move trackers: the CurrentMove tags of what she plays (its sequence, then its nodes, a node's after its children's).</summary>
	int SoundMoveNow()
	{
		int move = soundMove < 0 ? 0 : soundMove;
		var (q, tick) = Playing(); if ( q is not null ) foreach ( var (state, at, value) in q.IntSets ) if ( state == "MovementSystem.CurrentMove" && at <= tick ) move = value;
		foreach ( var n in GameNodesNow().Reverse() ) if ( FaithPoses.GameNode( n ) is { } nq ) foreach ( var (state, _, value) in nq.IntSets ) if ( state == "MovementSystem.CurrentMove" ) move = value;
		return move;
	}

	/// <summary>The game's state-flow nodes what she shows stands for, outer first.</summary>
	IEnumerable<string> GameNodesNow()
	{
		switch ( shows )
		{
			case Shows.Stand: yield return "Locomotion Stateflow Node"; yield return "Stand Stateflow Node"; break;
			case Shows.Loco: yield return "Locomotion Stateflow Node"; yield return node switch { 0 => "Fwd Node", 1 => "FwdLeft Node", 2 => "FwdRight Node", _ => "Bwd Node" }; break;
			case Shows.Clip: yield return "Jump Node"; break;
			case Shows.Air when airSeq is not null && ReferenceEquals( airSeq, crouchJumpOn ) && !falls: yield return "CrouchJump Node"; break;
			case Shows.Air: yield return coiled ? "Coil Node" : springboarding ? "Springboard Node" : JumpsOff( airSeq ) ? "JumpFromSplineOrHang Node" : falls ? "Fall Node" : "Jump Node"; break;
			case Shows.Sequence when missNode is not null: yield return missNode; break;
			case Shows.Sequence when pair is not null: yield return pairDoor is not null ? "PropSlave Node" : "DisarmAndAttack Slave Node"; break;
			case Shows.Sequence when seq is not null && ReferenceEquals( seq, boostSeq ): yield return "Slide BoostOut Node"; break;
			case Shows.Sequence when seq is not null && ReferenceEquals( seq, crouchJumpOn ): yield return "CrouchJump Node"; break;
			case Shows.Sequence when seq?.Name == "CrouchToStandSeq": yield return "CrouchToStand Node"; break;
			case Shows.Sequence: yield return seqHeavy ? "HeavyLanding Node" : seqNodeDriver is not null ? "SkillRollFast Node" : "SkillRoll Node"; break;
			// Slide Start (CrouchSlideSeq), then the Slide node (CrouchSlideEndSeq over and over): the pose's own split (Shown slideTick)
			case Shows.Slide: if ( FaithPoses.Sequence( "CrouchSlideSeq" ) is { } slideStart && slideTick < slideStart.Ticks ) yield return "Slide Start Node"; yield return "Slide Node"; break;
			case Shows.Crouch when slideToCrouchTick >= 0: yield return "SlideToCrouch Node"; break;
			// the Crouch node, and its CrouchWalk node while she moves (transitions name either: SlideToCrouch / CrouchJump -> Crouch Node)
			case Shows.Crouch: yield return "Crouch Node"; if ( held.Move.Length > 0.01f ) yield return "CrouchWalk Node"; break;
			case Shows.Vault: yield return "Vault Node"; break;
			case Shows.Wall: yield return wallMove == WallMoves.Turn180 ? "WallClimb180 Node" : wallMove == WallMoves.ShiftRight ? "WallClimbShiftRight Node" : wallMove == WallMoves.ShiftLeft ? "WallClimbShiftLeftNode" : wallSeq?.Name.Contains( "Vertical" ) == true ? "WallClimb Node" : wallLow ? "WallrunLow Node" : "Wallrun Node"; break;
			case Shows.Dash: yield return dashNode; break;
			case Shows.Slip: yield return SlipNode; break;
			case Shows.Corner: yield return CornerNode; break;
			case Shows.Zip: yield return ZipNode; break;
			case Shows.Bar: yield return FaithPoses.BarNode; if ( bar is not null ) yield return bar.Name; break;
			// a ladder or pipe: the Ladder / Pipe Stateflow Node, then the Faith.Ladder / Faith.PipeClimb node (their CurrentMove tags start the
			// pipe and ladder patches: handsteps, pipeslide, piperelease, landintopipe ...)
			case Shows.Rail: if ( railLine is null ) break; yield return railLine.Pipe ? "Pipe Stateflow Node" : "Ladder Stateflow Node"; if ( RailNodeName() is { } railNode ) yield return railNode; break;
			case Shows.Hang: yield return "Hang Node"; if ( hang == Hangs.Into ) yield return "IntoHang Node"; else if ( hang == Hangs.Idle ) { yield return "Hangidle Stateflow Node"; if ( hangQt ) yield return hangLeft ? "HangIdleLeftQuickTurn Node" : "HangIdleRightQuickTurn Node"; } break;
		}
	}

	/// <summary>Character.EnableMovementEventTags: set by a BoolGameStateTag of a node she is in (Locomotion, crouch, wall-runs, dashes).</summary>
	bool MovementEventTags() => GameNodesNow().Any( n => FaithPoses.GameNode( n )?.States.Any( w => w.What == "Character.EnableMovementEventTags" ) == true );

	/// <summary>The sound logic's turn: moves, marks, steps, rays, time, then what it plays.</summary>
	void SoundsStep( float dt )
	{
		if ( dt <= 0 || !SoundsReady() ) return;
		// her body's turn, for AngularSpeed
		float yaw = Body.IsValid() ? Body.WorldRotation.Yaw() : WorldRotation.Yaw();
		if ( !float.IsNaN( bodyYawWas ) ) angularSpeed = MathF.Abs( ((yaw - bodyYawWas + 540) % 360 - 180) * MathF.PI / 180 / dt ); bodyYawWas = yaw;
		float z = WorldPosition.z / Metre; if ( !float.IsNaN( heightWas ) ) verticalSpeed += ((z - heightWas) / dt - verticalSpeed) * (1 - MathF.Exp( -dt / 0.05f )); heightWas = z;
		int move = SoundMoveNow(); if ( move != soundMove ) { sounds.Moved( soundMove, move ); if ( SoundsLog ) Log.Info( $"Faith sounds: move {soundMove} -> {move}" ); soundMove = move; }
		Marks( dt );
		FootSteps( dt );
		sounds.CastRays();
		sounds.Tick( dt, null );
		Voices( dt );
	}

	/// <summary>The marks of the sequence she plays that the last frame passed: impacts, and FbTags beginning and ending.</summary>
	void Marks( float dt )
	{
		var (q, tick) = Marking(); float passed = dt * 60 + 1.5f;
		if ( q != markSeq )
		{
			// a sequence left: the tags it was in end
			if ( markSeq is not null ) foreach ( var m in markSeq.Marks ) if ( !m.Impact && m.To > m.From && markTick >= m.From && markTick < m.To ) sounds.Tagged( m.Id, false );
			// come into in its midst (a walk going on, a phase kept): what lies before is not hers
			markSeq = q; markTick = tick > passed ? tick - dt * 60 : -0.001f;
		}
		if ( q is null ) return; float was = markTick; markTick = tick;
		if ( tick < was )
		{
			// round again: at its end the marks it had left first, and in a loop from its in-branch on none from before that
			if ( was + passed >= q.Ticks ) foreach ( var m in q.Marks ) if ( m.From > was && m.From < q.Ticks ) Mark( q, m );
			was = q.BranchIns.FirstOrDefault( b => b.What == "LoopInBranch" ) is { } into && into.From > 0 && tick >= into.From && tick - into.From <= passed ? into.From - 0.001f : -0.001f;
		}
		foreach ( var m in q.Marks )
		{
			if ( m.From > was && m.From <= tick ) Mark( q, m );
			if ( !m.Impact && m.To > m.From && m.To > was && m.To <= tick ) sounds.Tagged( m.Id, false );
		}
	}
	void Mark( FaithSequence q, (float From, float To, int Id, bool Impact) m )
	{
		if ( m.Impact ) { Impact( m.Id ); return; }
		if ( SoundsLog ) Log.Info( $"Faith sounds: tag {m.Id} in {q.Name}" ); sounds.Tagged( m.Id, true );
	}

	/// <summary>The foot-plant scene op's steps (0x142f4dc90), per foot (its toe's channels): down until it lifts; a lifted one that plants steps if 10 ticks have passed.</summary>
	void FootSteps( float dt )
	{
		if ( FaithPoses.FootEvents is not { } ev || pose is null ) return; bool on = MovementEventTags();
		for ( int k = 0; k < 2; k++ )
		{
			if ( !on ) { stepFeet[k] = (true, stepFeet[k].Since); continue; }
			// the foot state's +0xf8 / +0xfc (0x142f3e550: feature DOFs +0x9c / +0xec, right +0xb0 / +0x100) are the TOE's speed and height
			float since = stepFeet[k].Since + dt * 60, vel = pose.Foot( k == 0 ? 2 : 6 ), height = pose.Foot( k == 0 ? 3 : 7 );
			bool planted = vel < ev.Speed && height < ev.Height, lifted = vel > ev.Speed && height > ev.Height; bool down = stepFeet[k].Down;
			if ( down ) { if ( lifted ) down = false; }
			else if ( planted ) { down = true; if ( since >= 10 ) { since = 0; Impact( k == 0 ? ev.Left : ev.Right ); } }
			stepFeet[k] = (down, since);
		}
	}

	/// <summary>A Sound entity got an event: its live voice is told it (made anew if it went quiet); Stop ends it.</summary>
	void Sounded( LogicGraph.Node node, int ev )
	{
		if ( Application.IsHeadless ) return; uint what = unchecked( (uint)ev );
		if ( SoundsLog ) Log.Info( $"Faith sounds: {sounds.NameOf( node.Data["Sound"] )} <- {what}" );
		if ( !live.TryGetValue( node, out var v ) )
		{
			if ( what == SoundGraph.Stop || sounds.NameOf( node.Data["Sound"] ) is not { } patch || Patch( patch ) is not { } graph ) return;
			// worn by the player's own s&box body: her moves are heard, her voice is not (her breathing emotes, me_sound/character/faith/vocal)
			if ( WearsPlayer && patch.Contains( "/vocal/" ) ) return;
			// made at half, to leave room where its layers play together, and played at twice that; the game's mix (FrostbiteMix) does the rest
			live[node] = v = new Live { Node = node, Patch = graph, Voice = new SoundGraphVoice( graph, soundShelf, soundRandom ) { Keep = true, Lasting = true, Level = 0.5f, Window = Scene.GetSystem<FrostbiteMix>()?.For( host ) }, At = WorldPosition, Volume = 2 };
		}
		// Start to a sound already playing is let go: a CompareFloat that triggers on every change of its property (character_velocity's,
		// MovingSpeedXZ > 0.7) sends it each frame she runs (ours: the SoundEntity's own handling is not read)
		if ( what == SoundGraph.Start && v.Started && !v.Ending ) return;
		if ( what == SoundGraph.Start ) v.Started = true;
		if ( what == SoundGraph.Stop ) { v.Ending = true; v.Started = false; }
		else
		{
			// wanted again while it ends: the stop is still told, then this, and it lives on (until 2026-12-25 it was dropped with the old voice)
			if ( v.Ending ) { if ( !v.Stopped ) v.Told.Add( SoundGraph.Stop ); (v.Ending, v.Again) = (false, true); }
			v.Told.Add( what );
		}
		if ( v.Heard.Count < 64 ) v.Heard.Add( what );
	}
	CatalystMount host => Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) as CatalystMount;
	static readonly Dictionary<string, SoundGraph> patches = new();
	/// <summary>A patch, read once (a small file; the first of each is read when it is first heard).</summary>
	SoundGraph Patch( string name ) { if ( !patches.TryGetValue( name, out var g ) && host?.Frostbite is { } fs ) patches[name] = g = SoundGraph.Read( fs, name ); return g; }

	/// <summary>A conversation of the emotes spoke: her line, from her head; its Finished when it is over.</summary>
	void Spoke( LogicGraph.Node conversation, List<LogicGraph.Line> lines )
	{
		// worn by the player's own s&box body: no lines of hers (her grunts and efforts); the conversation is over at once, so its cool-downs go on
		if ( WearsPlayer ) { sounds.Finished( conversation ); return; }
		if ( lines.Count == 0 || Scene.GetSystem<FrostbiteOneShots>() is not { } ears ) return;
		// a line cut off by a new one is over too: its conversation's Finished (the emotes' cool-down gates open by it)
		if ( speaking is not null && speakingFor is { } cut ) { speaking.Stop(); sounds.Finished( cut ); }
		var node = conversation; speakingFor = node;
		if ( SoundsLog ) Log.Info( $"Faith sounds: says {lines[0].Wave}" );
		speaking = ears.Say( host, lines[0].Wave, () => BoneWorld( "Head" )?.Position ?? WorldPosition, () => { if ( speakingFor == node ) { speaking = null; speakingFor = null; } sounds?.Finished( node ); } );
		if ( speaking is null ) sounds.Finished( node );
	}

	/// <summary>
	/// The live voices: their parameters and places, what was made goes out, the next moments are made; faith_vo_mixer by her line's peak.
	/// How loud is the game's mix, as for every sound of the mount (FrostbiteMix, 2026-12-22): each voice plays in the one HDR window, tells it
	/// its power, and is suspended under its bottom. Before, her sounds had a window of their own (the loudest of hers, never under 80 dB)
	/// with no headroom, and a level of ours on top: 9 dB louder than the game at mec_ambience_volume 0.1, 19 at 0.3.
	/// </summary>
	float frameTime = 1 / 60f;
	void Voices( float dt )
	{
		frameTime += (MathF.Min( dt, 0.25f ) - frameTime) * (dt > frameTime ? 0.5f : 0.05f);   // rises at once with a slow frame, falls slowly
		var mix = Scene.GetSystem<FrostbiteMix>();
		// faith_vo_mixer: the VuMeter (Peak) of her lines' patches, 0.01..0.02 -> 0..1, then attack 20 / release 2 a second
		voPeak = speaking?.Peak( 0.05f ) ?? 0;
		float want = Math.Clamp( (voPeak - 0.01f) / 0.01f, 0, 1 ); voMix += Math.Clamp( want - voMix, -2 * dt, 20 * dt );
		var ear = Scene.Camera?.WorldPosition ?? WorldPosition;
		foreach ( var v in live.Values )
		{
			v.At = sounds.Get( v.Node, TransformField ) is SysM m ? MeshSetModelLoader.ToSbox( m.Translation ) * Metre : WorldPosition;
			float far = Vector3.DistanceBetween( v.At, ear ) / Metre;
			if ( v.Streams is null ) continue;
			mix?.Add( v.Voice.Power ); bool suspended = mix is not null && mix.Suspended( ref v.Below, v.Voice.Loudest, dt );
			v.Handles ??= new SoundHandle[v.Streams.Length];
			for ( int c = 0; c < v.Streams.Length; c++ )
			{
				if ( v.Handles[c] is null ) { v.Handles[c] = v.Streams[c].Play( 0 ); if ( v.Handles[c] is { } h ) { h.DistanceAttenuation = false; h.ReverbEnabled = false; h.AirAbsorption = false; h.DopplerScale = 0; h.OcclusionEnabled = false; } }
				if ( v.Handles[c] is { } hd ) { hd.Position = v.At; hd.SpacialBlend = Math.Clamp( far / 2, 0, 1 ); hd.Volume = suspended ? 0 : v.Volume * SoundLevels.Master; }
			}
		}
		if ( soundJob is { IsCompleted: false } ) return;
		// what was made goes out; quiet ones go
		foreach ( var v in live.Values.ToList() )
		{
			if ( v.Count > 0 ) { v.Streams ??= v.Made.Select( _ => FrostbiteStreams.Rent( SoundGraphVoice.Rate, 1 ) ).ToArray(); for ( int c = 0; c < v.Streams.Length; c++ ) v.Streams[c].WriteData( v.Made[c].AsSpan( 0, v.Count ) ); }
			float peak = 0; if ( v.Made is not null && v.Count > 0 ) foreach ( var row in v.Made ) for ( int i = 0; i < v.Count; i++ ) peak = MathF.Max( peak, MathF.Abs( row[i] ) / 32768f );
			v.Quiet = v.Told.Count == 0 && peak < 0.002f ? v.Quiet + dt : 0; v.Count = 0;
			// a sound entity's patch lives on (its timers - the breaths - count as nothing playing between them): only its Stop ends it
			if ( v.Ending && v.Voice.Over ) { Drop( v ); live.Remove( v.Node ); }
		}
		List<(Live, int)> due = null;
		foreach ( var v in live.Values )
		{
			if ( v.Again ) { v.Voice.Again(); (v.Again, v.Stopped) = (false, false); }
			foreach ( var w in v.Told ) v.Voice.Tell( w ); v.Told.Clear(); if ( v.Ending ) { v.Voice.End(); v.Stopped = true; }
			foreach ( var f in sounds.FieldsInto( v.Node ) ) if ( f != TransformField && sounds.Get( v.Node, f ) is { } val && Number( val ) is { } x ) v.Voice.Given[unchecked( (uint)f )] = x;
			v.Voice.Distance = Vector3.DistanceBetween( v.At, ear ) / Metre; 
			// the game's is the source's own, in all three directions (PhysicsNode, 0x142fe7f80); ours: her body's for all of them, not the hands' own swing.
			// Flat until 2026-12-25: a slide down a pipe was at no speed, and its patch silent
			v.Voice.Velocity = shows == Shows.Rail ? velocity.Length : new Vector2( velocity.WithZ( 0 ).Length, verticalSpeed ).Length;
			// made ahead by about three frames, 42 to 125 ms: a fixed 40 ms (2026-12-21, after "a bit delayed" at 125) ran dry whenever a frame
			// took longer than the lead, which is the stutter heard only with her (user 2026-12-22). The lead is s&box plumbing, not the game's.
			int queued = v.Streams?.Min( s => s.QueuedSampleCount ) ?? 0, lead = (int)(SoundGraphVoice.Rate * Math.Clamp( 3 * frameTime, 1 / 24f, 1 / 8f ));
			int room = Math.Min( lead - queued, v.Streams?.Min( s => s.MaxWriteSampleCount ) ?? SoundGraphVoice.Rate );
			room = room / SoundGraphVoice.Step * SoundGraphVoice.Step; if ( room > 0 ) (due ??= new()).Add( (v, room) );
		}
		if ( due is not null ) soundJob = Background.Run( () => { foreach ( var (v, count) in due ) { v.Made ??= Enumerable.Range( 0, Math.Max( 1, v.Patch.Around ) ).Select( _ => new short[SoundGraphVoice.Rate / 4] ).ToArray(); v.Count = v.Voice.Read( v.Made, count ); } } );
	}

	static float? Number( object v ) => v switch { float f => f, double d => (float)d, int i => i, bool b => b ? 1 : 0, uint u => u, _ => null };

	static void Drop( Live v )
	{
		if ( v.Streams is null ) { if ( v.Handles is not null ) foreach ( var h in v.Handles ) h?.Stop( 0.05f ); return; }
		for ( int c = 0; c < v.Streams.Length; c++ ) FrostbiteStreams.Return( v.Streams[c], v.Handles is { } hs && c < hs.Length ? hs[c] : null );
		v.Streams = null; v.Handles = null;
	}

	/// <summary>Leaving her mode: what plays stops; the logic is made anew next time.</summary>
	void SoundsStop()
	{
		foreach ( var v in live.Values ) Drop( v ); live.Clear(); speaking?.Stop(); speaking = null; sounds = null; soundsTried = false; soundMove = -1; markSeq = null;
	}
}
