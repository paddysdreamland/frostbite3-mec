using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;
using Sandbox.Npcs;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The body: which animation, how fast, which way it turns. Catalyst's clips carry the body along themselves, so for the ones that
// start, stop and turn the body goes by the clip, and for the ones that run on the clip goes by the body.
public sealed partial class CatalystEnemy
{
	/// <summary>What it plays, so that everybody sees the same.</summary>
	[Sync( SyncFlags.FromHost )] public string Clip { get; set; }
	[Sync( SyncFlags.FromHost )] public int Turns { get; set; }      // goes up with every start, so that the same one can begin again
	[Sync( SyncFlags.FromHost )] public float Rate { get; set; } = 1;
	[Sync( SyncFlags.FromHost )] public bool Once { get; set; }
	/// <summary>Where in the clip it comes in, in seconds: as the game branches into a path link's clip in phase, past its run-up.</summary>
	[Sync( SyncFlags.FromHost )] public float ClipFrom { get; set; }

	string pace; bool clipMoves, fighting, walking, rush; MotionClip one; float at, yawFrom, yawTo; TimeUntil oneOff;
	// for clips that were taken against something: they turn just as they were taken, and the body gets to where it has to be for them
	bool placed; float course, lag; Vector3 slide;
	/// <summary>How long the game gives two of them to line up (AlignmentMaxDuration, nine ticks).</summary>
	const float Settles = 0.15f, Degrees = 180 / MathF.PI;

	/// <summary>One of its own clips. A Sentinel has no jog: he runs.</summary>
	MotionClip Find( string name ) => arms is not null && name.StartsWith( "Attack_" ) ? clips.GetValueOrDefault( arms + "_" + name ) : clips.GetValueOrDefault( family + "_" + name ) ?? clips.GetValueOrDefault( "T_" + family + "_" + name ) ?? (name.StartsWith( "Combat_Jog" ) ? Find( "Combat_Run" + name["Combat_Jog".Length..] ) : null);

	void Play( MotionClip clip, bool once, float rate = 1, float from = 0 )
	{
		if ( clip is null ) return; rate = MathF.Round( rate * 20 ) / 20;
		if ( Clip == clip.Name && !once && !Once ) { if ( Rate != rate ) Rate = rate; return; }
		Clip = clip.Name; Once = once; Rate = rate; ClipFrom = from; Turns++;
	}

	/// <summary>A clip that has the body to itself until it is over, brings it round to a direction and takes it along over the ground. One that goes on is part of a walk: the way stays, and it steers by it.</summary>
	void Act( MotionClip clip, float toYaw, bool goesOn = false )
	{
		if ( clip is null ) return;
		onward = goesOn; held = 0; if ( !goesOn ) { Halt(); walking = false; } stretch = 1; stumbles = blow = placed = last = false; with = null; lag = 0; slide = default;
		one = clip; at = 0; clipMoves = true; yawFrom = WorldRotation.Yaw(); yawTo = yawFrom + Around( toYaw - yawFrom );
		// half a turn goes round the side the clip goes round
		float turn = clip.Turn[^1] * 180 / MathF.PI; if ( MathF.Abs( turn ) > 120 && MathF.Abs( yawTo - yawFrom ) > 90 && MathF.Sign( turn ) != MathF.Sign( yawTo - yawFrom ) ) yawTo += 360 * MathF.Sign( turn );
		Play( clip, true );
	}

	/// <summary>A clip that begins looking in a given direction, and perhaps in a given place. It may also have to end looking somewhere.</summary>
	void Set( MotionClip clip, float yaw, float? ends = null, Vector3? place = null )
	{
		float was = WorldRotation.Yaw(), whole = clip.Turn[^1] * Degrees; Act( clip, was ); placed = true;
		yawFrom = yaw; yawTo = yaw + whole + (ends is { } e ? Around( e - yaw - whole ) : 0); lag = Around( was - yaw ); slide = place is { } p ? (p - WorldPosition).WithZ( 0 ) : default;
	}

	static float Around( float degrees ) { degrees %= 360; return degrees > 180 ? degrees - 360 : degrees < -180 ? degrees + 360 : degrees; }

	/// <summary>Of a set that comes straight, and to either side by a quarter and a half turn, the one nearest to the turn needed.</summary>
	MotionClip Turning( string name, float by ) => MathF.Abs( by ) < 45 ? Find( name ) : Find( $"{name}_{(by > 0 ? "Left" : "Right")}_{(MathF.Abs( by ) < 135 ? 90 : 180)}" );

	/// <summary>One frame of a clip that moves the body: it turns as far as asked, spread as the clip spreads its own turn.</summary>
	void Carry()
	{
		float before = at; at += Time.Delta; float end = last ? one.Duration : MathF.Min( one.Leaves + Blend, one.Duration ); if ( FollowsUp() ) return;
		// one that is part of a walk goes by the way: it is over where that ends, or if it gets no farther
		if ( onward ) { if ( held > 0.2f || !Steer() ) { if ( held > 0.2f ) { again = 1; asks = 0; reached = 100; Halt(); } Done(); return; } yawTo += Math.Clamp( Around( Course - yawTo ), -240 * Time.Delta, 240 * Time.Delta ); }
		float whole = one.Turn[^1] * 180 / MathF.PI, share = MathF.Abs( whole ) > 5 ? one.TurnAt( at ) * 180 / MathF.PI / whole : Math.Clamp( at / MathF.Max( onward ? MathF.Min( end, 0.35f ) : end, 0.01f ), 0, 1 );
		if ( blow ) share = Aim( before, share ); if ( breaks ) { breaks = false; Done(); return; }     // the rest of three blows is for somebody who has felt the first
		course = placed ? yawFrom + one.TurnAt( at ) * Degrees + (yawTo - yawFrom - whole) * (blow ? share : Math.Clamp( at / MathF.Max( end, 0.01f ), 0, 1 )) : yawFrom + (yawTo - yawFrom) * share;
		Face( course + lag * MathF.Max( 1 - at / Settles, 0 ) );
		var clip = one; Travel( before );
		if ( !clipMoves || one != clip ) return;       // it has run into something else
		foreach ( var m in clip.Moments ) if ( m.At <= at && (m.At > before || before == 0) ) { Marked( m ); if ( !this.IsValid() || one != clip ) return; }
		if ( onward ) Pace( one.SpeedAt( at ) );
		if ( at < end - Blend ) return;
		if ( clip.Name.Contains( "_To_Combat" ) || clip.Name.Contains( "_Deploy" ) ) Armed = true;
		if ( last ) { Bump( float.MaxValue ); return; }
		Done();
		// a row of light blows that has been broken off ends with a step back to where it stands ready
		if ( clip.Name.Contains( "_Light" ) && arms is null && clip.Moments.Any( m => m.Name == "ComboFail" ) && clip.Leaves < clip.Duration && EnemyClips.BreaksOff( family ) is { } back && clips.TryGetValue( back, out var steps ) && fighting ) Act( steps, enemy.IsValid() ? Towards( enemy ) : WorldRotation.Yaw() );
	}

	void Done() { pairing = false; comboCache = null; if ( doing?.Kind == "MeleeAttack" ) doingSince = 0; if ( blow && stumbles is false && one?.Name.Contains( "_Beatdown" ) == true ) followTill = -1; clipMoves = blow = stumbles = placed = last = onward = false; with = null; one = null; }
	/// <summary>The clip is part of a walk; and for how long it has been held up in that.</summary>
	bool onward; float held;

	/// <summary>s&amp;box lets one sequence fade into the next; a clip that is done early by that much does not stand still at its end.</summary>
	const float Blend = 0.12f;

	void Face( float yaw ) => WorldRotation = Rotation.FromYaw( yaw );

	void Pace( float metres )
	{
		pacing = MathF.Max( metres * Metre, 1 );
	}

	void Walk()
	{
		bool moving = pace is not null && Steer(); float speed = going.Length / Metre; if ( crossing is not null ) return;
		float to = !enemy.IsValid() ? WorldRotation.Yaw() : Rotation.LookAt( ((sensed < 1 ? enemy.WorldPosition : seenAt) - WorldPosition).WithZ( 0 ) ).Yaw(), by = Around( to - WorldRotation.Yaw() );

		// it has only just seen somebody: from strolling into a fighting stance, turning to them in the same move
		// (the deploy table decides; a kind it has rows for and none fits draws nothing: the Shock Protector goes straight into his stance, user 2026-12-19)
		if ( enemy.IsValid() && !fighting ) { fighting = true; if ( arms is null && (!moving || speed < 0.5f) && (Picks( EnemyClips.Deploys, ("CL_Game.IdleTurn.Angle", Ant( by )), ("AI.AlertMode", 2), ("AI.FastDeploy_Bool", FastDeploy) ) ?? (EnemyClips.Covers( EnemyClips.Deploys, Archetype ) ? null : Turning( "Patrol_To_Combat", by ))) is { } drawn ) { Act( drawn, to ); return; } }
		// A Sentinel has an animation for calming down, a Protector none for putting the baton away. Whoever must not fight anybody does so soon.
		if ( !enemy.IsValid() && (fighting || Armed) && (!fighting || doingSince > (NpcConVars.NoTarget ? 1 : 4)) ) { bool stood1 = fighting; fighting = Armed = false; if ( stood1 && !moving && Find( "Combat_To_Patrol" ) is { } calms ) { Act( calms, WorldRotation.Yaw() ); return; } }

		if ( moving )
		{
			float course = Course, round = Around( course - WorldRotation.Yaw() );
			if ( pace == "Back" )
			{
				var back = Find( "Combat_Run_Bwd" ) ?? Find( "Combat_Walk_Bwd" ); if ( !walking && back is not null && Find( (back.Name.Contains( "_Walk_" ) ? "Combat_Walk_Bwd" : "Combat_Run_Bwd") + "_Start" ) is { } sets && Fits( sets, course ) ) { walking = true; Act( sets, course, true ); return; }
				walking = true; Pace( back?.Speed ?? 2.5f ); Ease( course, 240 ); Play( back, false, Match( back, speed ) ); return;
			}
			if ( !walking && rush ) walking = true;
			if ( !walking ) { walking = true; if ( Turning( fighting ? $"Combat_{pace}_Fwd_Start" : "Patrol_Walk_Fwd_Start", round ) is { } first && Fits( first, course ) ) { Act( first, course, true ); return; } }
			if ( fighting && pace is "Run" or "Jog" && MathF.Abs( round ) > 55 && speed > 2.5f && cornered > 1.5f && Find( $"Combat_{pace}_Fwd_Turn_{(round > 0 ? "Left" : "Right")}_{(MathF.Abs( round ) < 135 ? 90 : 180)}" ) is { } bend && Fits( bend, course ) ) { cornered = 0; Act( bend, course, true ); return; }
			// where it knows it will stop, it begins to as far before that as its last steps take it
			if ( fighting && walking && speed > 2.5f && MathF.Abs( round ) < 25 && doing?.Kind is "FindGoodFiringPos" or "Investigate" && Stops( speed ) is { } slows && Left is var left && slows.WayAt( slows.Leaves ).Length() is var takes && left < takes + 0.2f && left > takes * 0.5f ) { Act( slows, course ); stretch = left / MathF.Max( takes, 0.1f ); return; }
			var run = Find( fighting ? $"Combat_{pace}_Fwd" : "Patrol_Walk_Fwd" ); Pace( run?.Speed ?? 2 ); Ease( course, Rounds + (speed < 2.5f ? 120 : 0) ); Play( run, false, Match( run, speed ) );
			return;
		}

		if ( walking )
		{
			walking = false;
			// It runs out over a few steps, as far as there is ground for it. Whoever has decided to stop stands still already: what counts is how it went until then.
			if ( halted < 0.12f && coasts.Length / Metre > speed ) speed = coasts.Length / Metre; coasts = default; var stop = Stops( speed ); bool backs = Clip?.Contains( "_Bwd" ) == true;
			if ( stop is not null && (backs || Clip?.Contains( "_Walk_" ) == true) && speed > 0.5f ) { Act( stop, backs ? to : WorldRotation.Yaw() ); return; }
			if ( speed > 1.5f && stop is not null )
			{
				// if they are to a side or behind, it comes round to them with its last steps
				bool comes = fighting && facesEnemy && MathF.Abs( by ) > 55; if ( comes ) stop = Find( stop.Name[(stop.Name.IndexOf( family ) + family.Length + 1)..] + $"_{(by > 0 ? "Left" : "Right")}_{(MathF.Abs( by ) < 135 ? 90 : 180)}" ) ?? stop;
				if ( (!enemy.IsValid() || Flat > stop.WayAt( stop.Leaves ).Length() + 1) && Fits( stop, comes ? to : WorldRotation.Yaw() ) ) { Act( stop, comes ? to : WorldRotation.Yaw() ); return; }
			}
		}
		// on the spot it only ever turns by stepping round; as long as it need not, the head does it (user report 2026-12-17: the body slid round)
		if ( fighting && facesEnemy && MathF.Abs( by ) > (Shoots && Armed ? 75 : 45) ) { Act( Turning( "Combat_Aim_Turn", by ) ?? Find( $"Combat_Aim_Turn_{(by > 0 ? "Left" : "Right")}_90" ), to ); return; }
		// now and then it shifts about, swings the baton, rolls its neck
		bool engaged = enemy.IsValid() && lettingBe;
		if ( fighting && oneOff && doing?.Kind == "Idle" && doingSince > 1 && Pastimes( engaged ).Select( v => Find( "Combat_Idle_OneOff_V" + v ) ).Where( c => c is not null ).ToList() is { Count: > 0 } ways ) { oneOff = Game.Random.Float( 3, 6 ); Act( Game.Random.FromList( ways ), WorldRotation.Yaw() ); return; }
		// those with a gun have four ways to stand about, the two livelier ones a quarter as often
		if ( !fighting && Shoots ) { if ( idling is null || idleFor ) { idling = Find( Game.Random.Int( 9 ) switch { < 4 => "Patrol_Idle", < 8 => "Patrol_Idle_1", 8 => "Patrol_Idle_2", _ => "Patrol_Idle_3" } ) ?? Find( "Patrol_Idle" ); idleFor = idling?.Duration ?? 5; } Play( idling, false ); return; }
		Play( Find( fighting ? "Combat_Idle" : "Patrol_Idle" ) is var stands && fighting && !engaged && Find( "Combat_Idle_V2" ) is { } easy ? easy : stands, false );
	}

	/// <summary>How it comes to a stand from how it goes.</summary>
	MotionClip Stops( float speed ) => Find( Clip?.Contains( "_Combat_Walk_Bwd" ) == true ? "Combat_Walk_Bwd_Stop" : Clip?.Contains( "_Combat_Run_Bwd" ) == true ? "Combat_Run_Bwd_Stop" : Clip?.Contains( "_Combat_Walk_Fwd" ) == true ? "Combat_Walk_Fwd_Stop" : fighting ? $"Combat_{(speed > 5 || Shoots ? "Run" : "Jog")}_Fwd_Stop" : "Patrol_Walk_Fwd_Stop" );

	/// <summary>Which of the things they do while they wait belong to whom, in the middle of a fight and when they let somebody be (AI.Protector.CombatIdle_Chooser).</summary>
	int[] Pastimes( bool engaged ) => family != "Protector" ? [] : arms is not null ? engaged ? [3, 5, 11, 13, 15] : [2, 3, 5, 7, 13, 14, 15, 18] : engaged ? [3, 4, 5, 6, 11, 12, 13, 15, 19] : [2, 3, 5, 6, 7, 11, 12, 13, 14, 15, 18, 19];
	MotionClip idling; TimeUntil idleFor;

	TimeSince cornered = 100;
	void Ease( float yaw, float perSecond ) { float now = WorldRotation.Yaw(), by = Around( yaw - now ); Face( now + Math.Clamp( by, -perSecond * Time.Delta, perSecond * Time.Delta ) ); }
	static float Match( MotionClip clip, float speed ) => clip is null || clip.Speed < 0.1f || speed < 0.2f ? 1 : Math.Clamp( speed / clip.Speed, 0.6f, 1.4f );

	// ---- the head ----

	/// <summary>Where it looks, for everybody; only while <see cref="Looks"/>.</summary>
	[Sync( SyncFlags.FromHost )] public Vector3 LooksAt { get; set; }
	[Sync( SyncFlags.FromHost )] public bool Looks { get; set; }

	// how far the head goes from where the body faces, and how quickly: ours, the game has its own animation layer for it
	const float LookSide = 80, LookUp = 45, LookGives = 110, LookSpeed = 7;
	Rotation looking = Rotation.Identity; BoneCollection.Bone head, neck; Rotation headRests; Model boned;

	/// <summary>It has no say over where it goes just now: it stumbles, runs into something, falls.</summary>
	bool Reels => clipMoves && (placed || stumbles || last) || fall != Falls.No || IsAirborne;

	void Glance()
	{
		// nobody who is knocked about keeps their eyes on somebody (the user, 2026-12-17)
		if ( enemy.IsValid() && sensed < 3 && !Reels && !(clipMoves && one is not null && Within( "OwnHead" )) ) { var at = CalculateEyePosition( enemy ); if ( !Looks || LooksAt.Distance( at ) > 2 ) LooksAt = at; Looks = true; }
		else if ( Looks ) Looks = false;
	}

	/// <summary>What it holds. The animations move a bone in the hand for it, Wep_Root, where every weapon's own root belongs.</summary>
	[Property] public ModelRenderer Weapon { get; set; }
	BoneCollection.Bone grip, fist; string gripsAs;

	/// <summary>Turns neck and head towards whoever it has seen, on top of what the animation does with them.</summary>
	protected override void OnPreRender() { Poses(); LampStands(); foreach ( var w in wears ) if ( w.IsValid() ) w.Stand(); foreach ( var l in lamps ) if ( l.IsValid() ) l.Stand(); }

	void Poses()
	{
		if ( !Renderer.IsValid() || !Renderer.SceneModel.IsValid() || IsGoneLimp ) return;
		if ( boned != Renderer.Model )
		{
			boned = Renderer.Model; limbs = null; grip = boned.Bones.GetBone( "Wep_Root" ); fist = boned.Bones.GetBone( "RightHand" ); head = boned.Bones.GetBone( "Head" ); neck = boned.Bones.GetBone( "Neck1" ) ?? boned.Bones.GetBone( "Neck" );
			// which way the bone lies when the character looks straight ahead
			if ( Directory.Get( CatalystMount.MountIdent ) is CatalystMount { Frostbite: not null } host && host.Skeletons.All.FirstOrDefault( k => k.Name.EndsWith( "/skeleton_enemy", StringComparison.OrdinalIgnoreCase ) ) is { } s && Array.IndexOf( s.Bones, "Head" ) is >= 0 and var i ) headRests = CatalystLevel.ToTransform( s.Model[i] ).Rotation; else head = null;
			if ( head is not null && neck is not null ) FindTurning();
		}
		if ( made?.Gun is not null ) PointGun(); Stands(); bool Where( BoneCollection.Bone bone, out Transform at ) => Renderer.TryGetBoneTransform( bone, out at );
		if ( Weapon.IsValid() && grip is not null && Where( grip, out var hand ) ) Weapon.WorldTransform = hand;
		if ( Weapon.IsValid() && moves is not null && fist is not null && EnemyClips.Grip( gripsAs ??= EnemyClips.Family( made?.Type ?? "" ) ) is { } lies && Where( fist, out var palm ) ) Weapon.WorldTransform = palm.WithScale( 1 ).ToWorld( lies );
		if ( head is null || neck is null || !Where( head, out var h ) || !Where( neck, out var n ) ) return;
		var ahead = h.Rotation * headRests.Inverse * Vector3.Forward; var want = Rotation.Identity;
		if ( Looks && aimsBy <= 0 )      // aiming has the head in it
		{
			var to = WorldRotation.Inverse * (LooksAt - h.Position); var angles = Rotation.LookAt( to ).Angles(); float side = Around( angles.yaw ), up = Around( angles.pitch );
			if ( MathF.Abs( side ) < LookGives ) want = Rotation.FromToRotation( ahead, WorldRotation * Rotation.From( Math.Clamp( up, -LookUp, LookUp ), Math.Clamp( side, -LookSide, LookSide ), 0 ).Forward );
		}
		looking = Rotation.Slerp( looking, want, Math.Clamp( LookSpeed * Time.Delta, 0, 1 ) );
		if ( looking.Angle() < 0.5f ) return;
		// The finished pose is changed, bone by bone with all that hangs on the head, and on every part of the outfit: what one sets as an
		// override only comes in with the next frame, and in a quick move the head then stays behind the neck (user report 2026-12-17).
		var half = Rotation.Slerp( Rotation.Identity, looking, 0.5f ); var headGoes = n.Position + half * (h.Position - n.Position);
		foreach ( var (part, necks, heads) in turning )
		{
			if ( !part.IsValid() || part.SceneModel is not { } shown || !shown.IsValid() ) continue;
			foreach ( int i in necks ) { var t = shown.GetBoneWorldTransform( i ); shown.SetBoneWorldTransform( i, t with { Position = n.Position + half * (t.Position - n.Position), Rotation = half * t.Rotation } ); }
			foreach ( int i in heads ) { var t = shown.GetBoneWorldTransform( i ); shown.SetBoneWorldTransform( i, t with { Position = headGoes + looking * (t.Position - h.Position), Rotation = looking * t.Rotation } ); }
		}
	}
	readonly List<(SkinnedModelRenderer Part, int[] Necks, int[] Heads)> turning = new();

	/// <summary>The bones of each part of the outfit that go with the neck, and those that go with the head.</summary>
	void FindTurning()
	{
		turning.Clear();
		foreach ( var part in Renderer.GameObject.Parent.GetComponentsInChildren<SkinnedModelRenderer>() )
		{
			if ( part.Model is not { } m ) continue; var necks = new List<int>(); var heads = new List<int>();
			foreach ( var bone in m.Bones.AllBones )
				for ( var up = bone; up is not null; up = up.Parent ) { if ( up.Name == head.Name ) { heads.Add( bone.Index ); break; } if ( up.Name == neck.Name ) { necks.Add( bone.Index ); break; } }
			if ( necks.Count + heads.Count > 0 ) turning.Add( (part, necks.ToArray(), heads.ToArray()) );
		}
	}
	bool IsGoneLimp => Renderer.GetComponent<ModelPhysics>().IsValid();      // dead, or lying there for a moment

	// ---- for everybody ----

	string shown; int shownTurn = -1;

	protected override void OnUpdate()
	{
		base.OnUpdate(); if ( this.IsValid() ) { Hear(); }
		if ( !this.IsValid() ) return; Appears(); Shows(); Embody(); if ( Looks && Reels && Networking.IsHost ) Looks = false;
	}

	void Shows()
	{
		if ( !Renderer.IsValid() || !Renderer.SceneModel.IsValid() ) return;
		// Until its mind has chosen its first clip (its kind and clips are still being read) it stands in its model's own patrol idle, which is the
		// first thing it plays anyway: the model's pose without any was seen, arms out (user, 2026-12-19, a Sentinel).
		if ( Clip is null ) { if ( shown is null && Renderer.Sequence.SequenceNames?.FirstOrDefault( n => n.EndsWith( "_Patrol_Idle" ) ) is { } stands ) { Renderer.Sequence.Blending = true; Renderer.Sequence.Looping = true; Renderer.Sequence.Name = stands; shown = stands; } return; }
		if ( shown != Clip || shownTurn != Turns )
		{
			Renderer.Sequence.Blending = true; Renderer.Sequence.Looping = !Once;
			if ( shown == Clip ) Renderer.Sequence.Time = ClipFrom; else { Renderer.Sequence.Name = Clip; if ( ClipFrom > 0 ) Renderer.Sequence.Time = ClipFrom; }
			shown = Clip; shownTurn = Turns;
		}
		if ( Renderer.PlaybackRate != Rate ) Renderer.PlaybackRate = Rate;
	}
}
