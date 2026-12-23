using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Those who shoot. Which way of firing belongs to which distance, how many bullets there are in it and every how many are meant to hit, how long
// they wait and what makes them miss is the game's (PamAIFireManagerData, PamAICoordinatorData), and so are the gun and its bullets. How they
// move about while at it is ours, after the distances their decision tree has.
public sealed partial class CatalystEnemy
{
	bool Shoots => kind?.Gun is not null;
	float Fires( string name, float otherwise = 0 ) => kind.Fire?[name] is { } v ? Convert.ToSingle( v ) : otherwise;

	/// <summary>It has its gun up and points it where it looks.</summary>
	[Sync( SyncFlags.FromHost )] public bool Aims { get; set; }
	TimeSince shotLast = 100;      // of every machine

	int burst, between, spent; string manner; TimeUntil nextShot, nextBurst; bool reloads, weak; float unseen;

	// ---- what it does with it ----

	/// <summary>
	/// RangedAttack's phases (its think and update, 0x1439A98E0). Within PreferredAttackDist and its margin, with them in front of it: closer than
	/// TooCloseDistance it backs away BackAwayDistance facing them; else it stands a second while its fire manager shoots. Farther off it walks nearer
	/// with its gun up until PreferredAttackDist. Where there is no way to them it does not move at all, and shoots from where it stands (the user, 2026-12-17).
	/// That it then and when facing away waits a moment facing them is ours.
	/// </summary>
	void Ranged( AiNode n )
	{
		if ( enemy is null ) { finished = true; return; }
		float likes = n.Setting( "PreferredAttackDist", 20 ), margin = n.Setting( "PreferredAttackDistMargin", 5 ), far = (enemy.WorldPosition - WorldPosition).Length / Metre;
		if ( phase == 0 ) phase = far <= likes + margin && Facing( 0.25f ) ? (far < n.Setting( "TooCloseDistance", 5 ) ? 3 : 1) : 2;
		switch ( phase )
		{
			case 1: Rest( 1, true ); break;
			case 3: if ( Away( n.Setting( "BackAwayDistance", 5 ) ) is { } to ) action = () => Backing( to, 0.25f ); else Rest( 1, true ); break;
			default: if ( far <= likes || !Reachable() ) Rest( 0.5f, true ); else action = () => Approach( likes, "Walk" ); break;
		}
		next = 0;
	}

	/// <summary>Whoever comes too near gets the butt of the gun.</summary>
	void Defends( AiNode n )
	{
		// they have got away meanwhile
		if ( Flat > n.Setting( "FailXZDistance", 4 ) ) { nextBlow = 0; return; }
		// which side they are on decides which way he swings it, and those to a side go round as far as half a turn (AI.ReactiveAttackContextDatabase)
		float to = Towards( enemy ), by = Around( to - WorldRotation.Yaw() ); string hand = by > 0 ? "Left" : "Right"; burst = 0;
		// by the reactive attack table (AI.ReactiveAttackContextDatabase: where they are, in degrees to the right, and how near; within 1.75 m the short ones)
		var clip = Picks( EnemyClips.Reactive, ("Ai.AimLeftRight", -by), ("AI.DistanceToPlayer", Flat), ("EnforcerUsePatrolAttack", 0) ) ?? (MathF.Abs( by ) > 55 ? Find( $"Combat_Idle_Attack_Turn_{hand}_90" ) : Find( $"Combat_Idle_Attack_Fwd_{hand}_{(Flat < 1.75f ? 1 : 3)}m" )); if ( clip is null ) { nextBlow = 1; return; } Strike( clip, n, to );
	}

	/// <summary>Somebody stands right in front of him while his gun is still down: there is a blow for that as well, before he raises it. When the game uses it is our reading of the name of its switch, EnforcerUsePatrolAttack.</summary>
	bool Surprised()
	{
		if ( !Shoots || Armed || !enemy.IsValid() || sensed > 0.5f || Flat > 1.75f || !nextBlow || fighting || MathF.Abs( Around( Towards( enemy ) - WorldRotation.Yaw() ) ) > 45 || Find( "Patrol_Idle_Attack_Fwd_1m" ) is not { Swings.Count: > 0 } clip || kind.Brain.Nodes.FirstOrDefault( n => n.Kind == "MeleeDefense" ) is not { } node ) return false;
		Strike( clip, node, Towards( enemy ) ); return true;
	}

	// ---- the trigger ----

	/// <summary>So many may fire at the same one at once (its group's FireTokensCount: two in all but a few of the game's groups).</summary>
	int FireTokens => Group?.Rules.FireTokens ?? Coordinator?.Rules?.Groups.FireTokens ?? 2;
	/// <summary>Not before this does it fire at somebody it has just taken on: a random half to whole second, divided by how many metres away they are (the aim check, 0x1439312B0).</summary>
	TimeUntil aimsIn;
	bool Turned => one?.Name.Contains( "_Combat_Aim_Turn" ) == true;
	/// <summary>The steps of setting off and stopping are taken with the gun up, and he may fire in them (AI.CanShoot).</summary>
	bool Paces => one?.Name.Contains( "_Combat_Walk_" ) == true;

	/// <summary>
	/// Shoots, if it may (the fire manager, 0x143998DB0, 0x1439931F0): in whatever state it is in, while it stands or walks with its gun up. It has had a
	/// moment to take aim, sees them, points at them, has no mate up close to them or in the way, and two others are not firing at them already.
	/// </summary>
	void Trigger()
	{
		if ( !Shoots ) return; if ( enemy is null || sensed > 0.5f ) unseen = MathF.Max( unseen, enemy is null ? 0 : sensed ); if ( reloads && !clipMoves ) reloads = false;
		bool fights = Armed && enemy.IsValid() && (!clipMoves || Paces) && pace is not ("Run" or "Jog") && !IsAirborne && doing?.Kind is not ("Suicide" or "FindNavmesh" or "Deploy" or "MeleeDefense");
		// a turn has the pointing in it already: until it is done, the gun goes as the animation goes
		Aims = Armed && enemy.IsValid() && (fights || clipMoves && Turned && one.Moments.FirstOrDefault( m => m.Name == "AimsAgain" ) is { } again && at >= again.At || doing?.Kind == "Investigate" && pace == "Walk" && (!clipMoves || Paces) || doing?.Kind is "Idle" or null && fighting && !clipMoves);
		if ( !fights ) { burst = 0; return; }
		if ( spent >= kind.Magazine ) { spent = 0; burst = 0; if ( Find( "Reload" ) is { } loads ) { reloads = true; Halt(); pace = null; walking = false; Act( loads, WorldRotation.Yaw() ); return; } }
		// coming out from behind something gives them a moment, and so does being as good as dead
		if ( sensed < 0.2f && unseen > 0 ) { if ( unseen > Fires( "CoverThreshold", 2.5f ) ) nextBurst = MathF.Max( nextBurst, Fires( "OutOfCoverCooldown", 1 ) ); unseen = 0; } bool low = HealthOf( enemy ) <= 30; if ( low && !weak ) { nextBurst = Fires( "CriticalCooldown", 4 ); burst = 0; } weak = low;
		float far = enemy.WorldPosition.Distance( WorldPosition ) / Metre;
		if ( burst == 0 )
		{
			if ( !nextBurst || !aimsIn || noticed < Fires( "AcquiredCooldown", 2 ) || sensed > 0.25f || far > Fires( "MaxDistance", 80 ) || OffAim > 6 ) return;
			// Faith's good moves make them hold their fire a while (AimingPenalties: in the game the aim check's timers)
			if ( Scene.GetSystem<CatalystDodges>()?.Evades( enemy ) == true ) return;
			// no shooting into a fight up close (IsAnotherAIInCloseQuarters: NearFriendCooldown), nor past a mate in the way (HoldFire_AngleToFriend)
			if ( Coordinator?.AnotherCloses( this ) == true || MateInWay() ) { nextBurst = Fires( "NearFriendCooldown", 0.4f ); return; }
			if ( Scene.GetAllComponents<CatalystEnemy>().Count( e => e != this && e.burst > 0 && e.enemy == enemy ) >= FireTokens ) return;
			// near: bursts, unless another of them is near whom it fights; from MidDistance on: single shots; between: automatic fire (fire modes 2, 1, 3)
			manner = far < Fires( "NearDistance", 25 ) && Coordinator?.AnotherNear( this ) != true ? "BurstFire" : far >= Fires( "MidDistance", 70 ) ? "SingleFire" : "AutoFire"; burst = manner == "SingleFire" ? 1 : (int)Fires( manner + "_BulletsCount", 3 ) + Game.Random.Int( 0, (int)Fires( manner + "_RandomExtraBurstCount" ) ); nextShot = 0;
			Opens( manner == "SingleFire" ? 0 : MathF.Min( burst, kind.Magazine - spent ) * kind.Gun.Every ); if ( Friend is not null ) Words?.Raise( "VO_AI_StartFiring", this, enemy );
		}
		if ( !nextShot ) return; nextShot = kind.Gun.Every; burst--; spent++; Pull( far );
		if ( burst == 0 ) nextBurst = manner == "SingleFire" ? Fires( "SingleShoot_Pause", 1.2f ) : Fires( manner + "_PauseTime", 0.5f ) + Game.Random.Float( 0, Fires( manner + "_RandomExtraPauseTime" ) );
	}

	/// <summary>Degrees between where the gun points and where it should.</summary>
	float OffAim => beyond + MathF.Max( MathF.Abs( Around( aimYaw - wantYaw ) ), MathF.Abs( aimPitch - wantPitch ) );

	bool MateInWay()
	{
		var from = EyePosition; var way = (CalculateEyePosition( enemy ) - from).Normal; float far = enemy.WorldPosition.Distance( WorldPosition ), angle = Fires( "HoldFire_AngleToFriend", 2 );
		return Scene.GetAllComponents<CatalystEnemy>().Any( e => e != this && e.Health >= 1 && e.WorldPosition + Vector3.Up * 1.2f * Metre - from is var to && to.Length < far && Vector3.Dot( to, way ) > 0 && Vector3.GetAngle( to, way ) < angle + MathF.Atan( 0.35f * Metre / MathF.Max( to.Length, 1 ) ) * Degrees );
	}

	/// <summary>
	/// One shot. Of so many only the last is meant to hit (BulletsTillDamageCount); the others go over their head, half of MaxMissDistance above where it
	/// aims and a spread round that, less so up close (0x143983470: within twice MaxMissDistance, at least five metres). Point blank every shot is meant:
	/// the game says so within NearDistance and for a value of Faith's not known; here within five metres (ours).
	/// </summary>
	void Pull( float far )
	{
		between++; int every = (int)Fires( far < 5 ? "PointBlank_BulletsTillDamageCount" : manner + "_BulletsTillDamageCount", 3 ); bool meant = between >= every; if ( meant ) between = 0;
		// going backwards he shoots, but nothing he shoots hits: the loop has no AI.CanShoot in it, which is what AnimationAllowsHit asks for (our reading)
		if ( Clip?.Contains( "_Bwd" ) == true && !clipMoves ) meant = false;
		var from = Barrel is { } b ? b.Position : EyePosition + WorldRotation.Forward * 0.6f * Metre; var at = CalculateEyePosition( enemy ) + Vector3.Down * 0.15f * Metre; float takes = at.Distance( from ) / (kind.Gun.Speed * Metre);
		if ( meant ) at += (enemy.GetComponentInChildren<PlayerController>() is { } p && p.IsValid() ? p.Velocity : enemy.GetComponent<Rigidbody>() is { } body && body.IsValid() ? body.Velocity : default) * takes;
		else
		{
			var way = (at - from).Normal; var side = way.Cross( Vector3.Up ).Normal; var over = (Vector3.Up - way * Vector3.Dot( Vector3.Up, way )).Normal; float most = Fires( "MaxMissDistance", 2 ), d = at.Distance( from ) / Metre, scale = MathF.Min( d, MathF.Max( 2 * most, 5 ) ) / MathF.Max( 2 * most, 5 );
			float a = Game.Random.Float( MathF.Tau ), r = MathF.Sqrt( Game.Random.Float() ); at += (over + (side * MathF.Cos( a ) + over * MathF.Sin( a )) * r) * most * 0.5f * scale * Metre;
		}
		Shot( from, (at - from).Normal, meant ? enemy : null );
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	void Shot( Vector3 from, Vector3 way, GameObject meant )
	{
		shotLast = 0; if ( (heardOf ?? mount ?? Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) as CatalystMount) is not { Frostbite: not null } host || (kind ?? made) is not { Gun: { } gun } k ) return;
		// A bullet does 20 damage near by and 2 far off, of Faith's three hundred in four points: like any blow it costs a whole point of hers, so here it costs
		// what a blow does. The number 4 they are down for besides (Damage) is what it takes off her shield of a hundred, as it seems, and nobody has one here.
		Scene.GetSystem<CatalystBullets>()?.Fire( host, gun, GameObject, meant, from, way, meant.IsValid() && Networking.IsHost ? Hurts : 0 ); if ( Application.IsHeadless ) return;
		if ( gun.Muzzle is not null ) Scene.GetSystem<CatalystEffects>()?.Play( host, gun.Muzzle, from, way );
		if ( gun.Sound is not null ) { var w = Weapon; Ears?.Play( host, gun.Sound, OneShot, () => w.IsValid() ? w.WorldPosition : from, 0, 0, [(Pitch, Game.Random.Float( gun.PitchFrom, gun.PitchTo )), (Noise, Game.Random.Float( 0.07f ))], within: 150 ); }
	}

	/// <summary>A burst begins: the gun's motor runs up with it, and after the last shot it echoes. How long the burst is, is known from the start. A single shot has neither.</summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	void Opens( float lasts )
	{
		if ( Application.IsHeadless || lasts <= 0 || (kind ?? made)?.Gun?.Sound is not { } sound || (heardOf ?? mount) is not { Frostbite: not null } host ) return; var w = Weapon;
		Ears?.Play( host, sound, FireStart, () => w.IsValid() ? w.WorldPosition : null, 0, 0, null, false, (lasts, FireStop), 150 );
	}
	static readonly uint FireStart = SoundGraph.Id( "FireStart" ), FireStop = SoundGraph.Id( "FireStop" );
	/// <summary>What the gun's blueprint sends its sound for every bullet, and the parameter for how high it is, by the hashes of their names.</summary>
	const uint OneShot = 1968287961, Pitch = 232604323, Noise = 700884299;

	/// <summary>The end of the barrel, as it is seen.</summary>
	Transform? Barrel => Weapon.IsValid() && (kind ?? made)?.Gun is { } gun ? Weapon.WorldTransform.WithScale( 1 ).ToWorld( CatalystLevel.ToTransform( gun.Barrel ) ) : null;

	// ---- where the gun points, for everybody ----

	float aimYaw, beyond, aimPitch, wantYaw, wantPitch, aimsBy, climbs; AimSpace space; BoneCollection.Bone[] aimed; int[] aimedFrom, aimedAs; Transform[] aimedWas, aimedNow; Model aimedOf;
	/// <summary>How fast the gun follows, in degrees a second, and how soon it is raised. The game has springs for it, whose units are not known.</summary>
	const float Swings = 240, Raises = 0.25f;

	/// <summary>Where it would have to point, from how it stands, and how far it has come there.</summary>
	void PointGun()
	{
		climbs = Math.Clamp( climbs + (shotLast < 0.12f ? Time.Delta / 0.15f : -Time.Delta / 0.3f), 0, 1 );       // how fast it goes up is ours
		aimsBy = Math.Clamp( aimsBy + (Aims ? 1 : -1) * Time.Delta / Raises, 0, 1 ); if ( aimsBy <= 0 ) { aimYaw = aimPitch = 0; return; }
		if ( Aims && Looks ) { var to = WorldRotation.Inverse * (LooksAt + Vector3.Down * 0.15f * Metre - (WorldPosition + Vector3.Up * 1.48f * Metre)); (wantYaw, wantPitch) = (MathF.Atan2( to.y, to.x ) * Degrees, MathF.Atan2( to.z, to.WithZ( 0 ).Length ) * Degrees); } else if ( !Aims || !Looks ) (wantYaw, wantPitch) = (0, 0);
		beyond = MathF.Max( MathF.Abs( wantYaw ) - 90, 0 ); (wantYaw, wantPitch) = (Math.Clamp( wantYaw, -90, 90 ), Math.Clamp( wantPitch, -64, 70 )); float Goes( float from, float to ) { float by = to - from, most = Swings * Time.Delta; return from + Math.Clamp( by * MathF.Min( 12 * Time.Delta, 1 ), -most, most ); } (aimYaw, aimPitch) = (Goes( aimYaw, wantYaw ), Goes( aimPitch, wantPitch ));
	}

	/// <summary>Turns the pose of the animation into one that points there, and lets the gun kick. Each bone has its part in it as it lies in the one above it.</summary>
	void Raise( Dictionary<string, Transform> into )
	{
		if ( aimsBy <= 0 || moves is null || (space ??= EnemyClips.Aims( gripsAs ??= EnemyClips.Family( made?.Type ?? "" ) )) is null ) return;
		if ( aimedOf != Renderer.Model )
		{
			// the bones it moves and those they hang on, the upper ones first
			aimedOf = Renderer.Model; var all = new List<BoneCollection.Bone>(); void Add( BoneCollection.Bone b ) { if ( b is null || all.Contains( b ) ) return; Add( b.Parent ); all.Add( b ); } foreach ( var b in aimedOf.Bones.AllBones ) if ( Array.IndexOf( space.Bones, b.Name ) is >= 0 and var i && space.Moves( i ) ) Add( b );
			aimed = all.ToArray(); aimedFrom = aimed.Select( b => b.Parent is null ? -1 : Array.IndexOf( aimed, b.Parent ) ).ToArray(); aimedAs = aimed.Select( b => Array.IndexOf( space.Bones, b.Name ) ).ToArray(); aimedWas = new Transform[aimed.Length]; aimedNow = new Transform[aimed.Length]; limbs = null; FindLimbs();
		}
		bool walks = Clip?.Contains( "_Walk_" ) == true || Clip?.Contains( "_Run_" ) == true; float kicks = shotLast < 0.12f && space.Kick is { Length: > 0 } ? shotLast * space.KickRate : -1; var kick = kicks >= 0 ? space.Kick[Math.Min( (int)kicks, space.Kick.Length - 1 )] : null;
		for ( int i = 0; i < aimed.Length; i++ )
		{
			if ( !Renderer.TryGetBoneTransformAnimation( aimed[i], out var at ) ) return; aimedWas[i] = at = at.WithScale( 1 ); int up = aimedFrom[i]; if ( up < 0 ) { aimedNow[i] = at; continue; }
			var own = aimedWas[up].ToLocal( at ); if ( aimedAs[i] >= 0 )
			{
				var (turn, move) = space.At( aimedAs[i], aimYaw, aimPitch, walks ); if ( kick is not null ) { turn *= kick.Turns[aimedAs[i]]; move += kick.Moves[aimedAs[i]]; } if ( climbs > 0 && space.Climb is { } climb ) { turn *= Rotation.Slerp( Rotation.Identity, climb.Turns[aimedAs[i]], climbs ); move += climb.Moves[aimedAs[i]] * climbs; }
				own = new( own.Position + move * aimsBy, own.Rotation * Rotation.Slerp( Rotation.Identity, turn, aimsBy ) );
			}
			aimedNow[i] = aimedNow[up].ToWorld( own ); if ( into.ContainsKey( aimed[i].Name ) ) into[aimed[i].Name] = aimedNow[i];
		}
	}
}
