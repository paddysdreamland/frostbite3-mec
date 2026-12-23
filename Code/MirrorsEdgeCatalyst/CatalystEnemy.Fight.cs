using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Npcs;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The fight: who may strike, how the body gets there, what a blow does, and what being struck does. The distances, pauses and damage
// are Catalyst's, and so is which animation belongs to what; how they are put together is ours, the game has that in its code.
public sealed partial class CatalystEnemy
{
	float Melee( string name, float otherwise ) => kind.Melee?[name] is { } v ? Convert.ToSingle( v ) : otherwise;

	// ---- whose turn it is ----

	TimeUntil nextBlow; TimeSince struckLast = 100;
	bool Striking => doing?.Kind == "MeleeAttack" || blow;

	/// <summary>When it last tried a blow, and last landed one; since when it has been at them; and how long it still lets them be.</summary>
	TimeSince engagedSince, attempted, landed; RealTimeUntil lettingBe = -1;

	// ---- the weapon ----

	/// <summary>Whether its weapon is out. It comes out when it first sees somebody, and before that nobody is struck with it.</summary>
	[Sync( SyncFlags.FromHost )] public bool Armed { get; set; }

	/// <summary>Draws it, turning to whom it has seen in the same move. Whoever is struck while at it begins again.</summary>
	/// <summary>
	/// Who has nothing to draw readies up all the same before a blow (the client's deploy animation, chosen by archetype in Ai.StandRelaxedToStand: a
	/// Sentinel's Fighter_DeployA or B), and only then is ready. The Shock Protector, whose archetype shares the Protectors' baton deploy, goes
	/// straight into his stance (the user, 2026-12-19): his glove readies itself as it charges.
	/// </summary>
	bool Draws()
	{
		// the deploy table (CL_LocolDeployStartContextDatabase: by kind, weapon and how far it has to turn). A kind it has rows for and none fits draws nothing
		// (the Shock Protector); what is ours by the clips' names is only for kinds it has no rows for at all
		float to = Towards( enemy ), by = Around( to - WorldRotation.Yaw() ); var clip = Picks( EnemyClips.Deploys, ("CL_Game.IdleTurn.Angle", Ant( by )), ("AI.AlertMode", 2), ("AI.FastDeploy_Bool", FastDeploy) );
		if ( clip is null && !EnemyClips.Covers( EnemyClips.Deploys, Archetype ) ) { clip = Turning( "Patrol_To_Combat", by ) ?? Find( "Patrol_To_Combat" ); if ( WeaponClosed is null && !Shoots ) clip = family == "Sentinel" ? new[] { "Fighter_DeployA", "Fighter_DeployB" }.Select( n => clips.GetValueOrDefault( n ) ).Where( c => c is not null ).OrderBy( _ => Game.Random.Float() ).FirstOrDefault() ?? clip : null; }
		if ( clip is null ) { Armed = true; return false; }
		fighting = true; pace = null; goal = null; Act( clip, to ); return true;
	}

	// ---- striking ----

	/// <summary>
	/// What each blow and each bullet that hits costs, of a hundred. In Catalyst it is a quarter (PamHumanHealthComponentData: 300 in four points), and two of them
	/// for a Sentinel's blow; but there she heals and cannot be in a crowd of them. Ten is the user's number for a sandbox (2026-12-17).
	/// </summary>
	[ConVar( "mec_damage", ConVarFlags.Replicated | ConVarFlags.Saved, Help = "What a blow or a bullet of Catalyst's enemies costs" )] public static float Hurts { get; set; } = 10;
	int swing; float swingFrom; MotionClip running;

	bool blow; float damage, yawAim; readonly HashSet<GameObject> struck = new(); const float Straight = 45;

	float Towards( GameObject who ) => Rotation.LookAt( (who.WorldPosition - WorldPosition).WithZ( 0 ) ).Yaw();

	/// <summary>
	/// Gets to where one of its blows fits, and strikes (the Melee action: the way there is the code's, which blow and when is ANT's in the game, and ours
	/// here after its clips). There is one from the spot, two metres ahead or to a side, and one out of a run. Done once it strikes; failed when they
	/// are out of reach or there is no way to them.
	/// </summary>
	int Attack( AiNode attack )
	{
		// the blow is part of it: it is over once the blow is (the brain has waited for the clip meanwhile)
		if ( swung ) { swung = false; return Ok; }
		if ( enemy is null ) return Fails;
		float to = Towards( enemy ), by = Around( to - WorldRotation.Yaw() );
		float Fits( MotionClip c ) => c is null ? 0 : Way( c, c.Strike ) + c.Reach;
		string to1 = by > 0 ? "Left" : "Right"; MotionClip side, near;
		// From the spot: the stand-attack table (CL_LocoIdleAttack, by the angle to them, kind, readied), which has a farther one ahead for some; out of a run
		// the run-attack table (CL_LocoMelee). Where a table has rows for its kind and none fits, there is no blow now. Without the tables, by names as before.
		bool tables = EnemyClips.Covers( EnemyClips.StandBlows, Archetype );
		if ( tables )
		{
			near = Picks( EnemyClips.StandBlows, ("CL_Game.IdleAttack.Angle", Ant( by )) ); if ( near is null ) { nextBlow = 0.5f; rush = false; return Fails; }
			side = near.Name.Contains( "_Fwd" ) || near.Name.Contains( "Close" ) ? null : near;
			if ( side is null && Flat > Fits( near ) + 0.5f && near.Name.EndsWith( "_2m" ) && clips.GetValueOrDefault( near.Name[..^2] + "4m" ) is { } far && !walking ) near = far;
		}
		else { side = MathF.Abs( by ) >= Straight ? Find( $"Attack_Idle_{to1}_90" ) ?? Find( $"Attack_Stand_{to1}_{(MathF.Abs( by ) < 135 ? 90 : 180)}" ) : null; near = side ?? Find( "Attack_Idle_Fwd_2m" ) ?? Find( "Attack_StandClose" ); if ( side is null && Flat > Fits( near ) + 0.5f && Find( "Attack_Idle_Fwd_4m" ) is { } far && !walking ) near = far; }
		// of the blows out of a run one it is just far enough away for; a Protector has one, a Sentinel several, two of them three blows long
		// Which one it will be it makes up its mind about on the way, or it would always be the one that begins farthest off.
		if ( (running is null || Flat < Fits( running ) - 0.6f) && EnemyClips.Covers( EnemyClips.RunBlows, Archetype ) ) running = Picks( EnemyClips.RunBlows, ("CL_Game.Melee.Angle", Ant( by )) ) is { Swings.Count: > 0 } picked && picked.Name.Contains( "_Fwd" ) && Way( picked, picked.Strike ) > 1 ? picked : null;
		else if ( running is null || Flat < Fits( running ) - 0.6f ) running = clips.Values.Where( c => c.Swings.Count > 0 && c.Name.StartsWith( (arms ?? family) + "_Attack_Run_" ) && !c.Name.Contains( "_Beatdown" ) && !c.Name.EndsWith( "0" ) | c.Name.Contains( "_Fwd" ) && Way( c, c.Strike ) > 1 && Fits( c ) <= Flat + 0.4f ).ToList() is { Count: > 0 } fit ? ByAngle( fit, by ) : null;
		rush = true;
		// those to a side go round as far as half a turn
		if ( (MathF.Abs( by ) < 135 || side is not null && !walking) && Flat <= Fits( near ) + 0.5f ) { Strike( near, attack, to ); swung = true; return Busy; }
		else if ( MathF.Abs( by ) < Straight && walking && running is not null && Flat <= Fits( running ) + 0.4f ) { Strike( running, attack, to ); swung = true; return Busy; }
		// the glove has blows out of a run to either side and behind him
		else if ( walking && MathF.Abs( by ) >= Straight && arms is not null && Find( $"Attack_Run_{to1}_{(MathF.Abs( by ) < 135 ? 90 : 180)}" ) is { Swings.Count: > 0 } round && Flat <= Fits( round ) + 0.4f ) { Strike( round, attack, to ); swung = true; return Busy; }
		else if ( MathF.Abs( by ) >= 135 && !walking ) Act( Turning( "Combat_Aim_Turn", by ) ?? Find( $"Combat_Aim_Turn_{(by > 0 ? "Left" : "Right")}_90" ), to );
		else if ( doingSince > 12 || Flat > attack.Setting( "FailXZDistance", 15 ) ) { nextBlow = attack.Setting( "TimeBetweenMeleeTickets", 1 ); rush = false; return Fails; }
		else
		{
			pace = "Run"; facesEnemy = true; if ( nextPath && tracked is { } meet ) { nextPath = 0.15f; goal = meet; GoTo( goal.Value, 0.8f * Metre ); }
			if ( !OnItsWay && doingSince > 0.6f ) { nextBlow = 2; rush = false; return Fails; }       // near enough to think of it, but there is no way to them
		}
		return Busy;
	}

	/// <summary>Straight on there are two, to either side of the middle; from twenty degrees on it is the one for that side.</summary>
	bool swung;

	static MotionClip ByAngle( List<MotionClip> fit, float by )
	{
		string want = by > 20 ? "_Left" : by < -20 ? "_Right" : by < 0 ? "_Fwd_V2" : "_Fwd"; return fit.FirstOrDefault( c => c.Name.EndsWith( want ) || want == "_Fwd" && (c.Name.EndsWith( "_V1" ) || c.Name.EndsWith( "_01" )) ) ?? Game.Random.FromList( fit );
	}
	static float Way( MotionClip c, float at ) => c.WayAt( at ) is var w ? MathF.Sqrt( w.X * w.X + w.Z * w.Z ) : 0;

	void Strike( MotionClip clip, AiNode attack, float to )
	{
		if ( clip is null ) return; damage = Hurts; swing = 0; swingFrom = 0; running = null; rush = false; Act( clip, to ); blow = true; yawAim = yawTo; struck.Clear(); struckLast = 0; attempted = 0;
		Coordinator?.Release( this, CatalystAiCoordinator.Attack ); Coordinator?.Release( this, CatalystAiCoordinator.Prepare );
		nextBlow = clip.Leaves + (attack?.Setting( "TimeBetweenMeleeTickets", 1 ) ?? 1); pace = null; goal = null; hitting = false;
	}

	/// <summary>On its way to the blow it goes on turning to whom it is for, and takes longer or shorter steps. Returns how much of its turn it has made.</summary>
	float reaches, lunge; bool breaks;
	float Aim( float before, float share )
	{
		lunge = 0;
		// The game lets it turn to whom it is meant for only within a short stretch before the blow (the sequence's warper): whoever is gone
		// by then is missed. Anybody in its way while the blow counts is struck, each once.
		// After one blow comes the next, if there are more in it: it turns anew from where it looks by then, and strikes everybody anew.
		if ( swing + 1 < one.Swings.Count && before > one.Swings[swing].To ) { if ( struck.Count == 0 && one.Name.Contains( "_Beatdown" ) ) breaks = true; swing++; struck.Clear(); yawFrom = yawTo = yawAim = course; swingFrom = before; }
		var now = one.Swings.Count > 0 ? one.Swings[swing] : new( one.Strike, one.StrikeEnd, one.AimFrom, one.AimTo, one.Reach ); reaches = now.Reach;
		if ( enemy.IsValid() && at <= now.AimTo ) yawTo = yawAim + Math.Clamp( Around( Towards( enemy ) - yawAim ), -60, 60 );
		if ( at >= now.From && before <= now.To ) Hit();
		if ( before > now.To && before - Time.Delta <= now.To && swing + 1 >= one.Swings.Count && struck.Count == 0 ) Misses();
		if ( before > now.From || !enemy.IsValid() ) { stretch = 1; return 1; }
		float left = Way( one, now.From ) - Way( one, before ), need = Flat - now.Reach + 0.1f; stretch = left > 0.15f ? Math.Clamp( need / left, 0, 1.7f ) : need > 0 ? 1 : 0;
		// knocked back a step first: that one is not aimed, but while it aims it is carried to where the blow reaches (the sequence's warper), a metre and a half at most
		if ( stumbles ) { stretch = 1; if ( at >= now.AimFrom && enemy.IsValid() ) { float short1 = MathF.Max( Flat - now.Reach + 0.1f - (one.WayAt( now.From ).Z - one.WayAt( at ).Z), 0 ); lunge = MathF.Min( Math.Clamp( short1 / MathF.Max( now.From - at, 0.05f ), 0, 5 ), short1 / MathF.Max( Time.Delta, 0.001f ) ); } }
		// a blow to the side whose clip has the turn in the body alone: it begins to turn at once, or it would be round in a twentieth of a second
		if ( swing == 0 && !placed && MathF.Abs( one.Turn[^1] ) <= 0.1f && MathF.Abs( yawTo - yawFrom ) > Straight ) return Math.Clamp( at / MathF.Max( now.AimTo, 0.05f ), 0, 1 );
		return MathF.Abs( one.Turn[^1] ) > 0.1f && swing == 0 && !placed ? share : Math.Clamp( (at - MathF.Max( now.AimFrom, swingFrom )) / MathF.Max( now.AimTo - MathF.Max( now.AimFrom, swingFrom ), 0.05f ), 0, 1 );
	}

	/// <summary>The blow lands on whoever is where the baton passes, in front of it (melee.attack.cone.angle, 0.785, to either side).</summary>
	void Hit()
	{
		foreach ( var who in Others().Append( enemy ).Where( w => w.IsValid() ).Distinct().ToList() )
		{
			var to = who.WorldPosition - WorldPosition; float flat = to.WithZ( 0 ).Length / Metre, above = to.z / Metre; if ( struck.Contains( who ) || Spared( who ) || who != enemy && GetDisposition( who ) != Disposition.Hostile ) continue;
			// how far and how wide is down for each of them
			if ( flat > MathF.Max( kind.Reach, 0.6f ) || above is > 1.5f or < -1.5f || Vector3.GetAngle( WorldRotation.Forward, to.WithZ( 0 ) ) > kind.Cone || !InSight( who ) ) continue;
			var at = who.WorldPosition + Vector3.Up * 1.3f * Metre; var away = to.WithZ( 0 ).Normal;
			if ( (who.GetComponent<IDamageable>() ?? who.GetComponentInChildren<IDamageable>()) is not { } body ) continue;
			if ( who.GetComponentInChildren<PlayerController>().IsValid() && !CatalystDodges.MayHurt( who ) ) continue;
			body.OnDamage( new DamageInfo( damage, GameObject, Weapon.IsValid() ? Weapon.GameObject : null ) { Origin = EyePosition, Position = at } ); landed = 0; Lands( who );
			struck.Add( who ); if ( struck.Count == 1 ) Hits( at ); HitHeard( who ); if ( !IsLiveTarget( who ) && who.GetComponentInChildren<PlayerController>().IsValid() ) Words?.Raise( "VO_AI_FaithCombatDeath", this, who );
			if ( who.GetComponentInChildren<PlayerController>().IsValid() ) Shove( who, away * Melee( "StrikePushDistance", 1 ) * Metre );
		}
	}

	bool hitting; float followTill = -1;
	/// <summary>
	/// The blow has landed. A Sentinel may put three more after it (FollowupAttackWindow), which nobody else does; all the others give their
	/// ticket back at once and let them be for a while.
	/// </summary>
	void Lands( GameObject who )
	{
		if ( hitting || who != enemy ) return; hitting = true; float window = Melee( "FollowupAttackWindow", 0 ); if ( window > 0 ) { followTill = Time.Now + window; return; }
		Coordinator?.Release( this, CatalystAiCoordinator.Attack ); LetBe();
	}

	/// <summary>The three blows of a Sentinel's beatdown. After the first and the second he breaks off if it has not landed.</summary>
	bool FollowsUp()
	{
		if ( Time.Now > followTill || !enemy.IsValid() || one is null || !blow || !Within( "FollowUp" ) || one.Name.Contains( "_Beatdown" ) ) return false; followTill = -1;
		var ways = clips.Values.Where( c => c.Name.Contains( "_Beatdown_Sequence_NEW" ) && c.Swings.Count > 1 ).ToList(); if ( ways.Count == 0 || Flat > 4 ) return false;
		Strike( Game.Random.FromList( ways ), kind.Brain.Nodes.FirstOrDefault( n => n.Kind == "MeleeAttack" && n.Settings is not null ), Towards( enemy ) ); return true;
	}

	/// <summary>Pushes a player so far. s&amp;box brakes whoever stands within a fifth of a second or so, which is what the five is for.</summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	void Shove( GameObject who, Vector3 far )
	{
		if ( !who.IsValid() || who.IsProxy || who.GetComponentInChildren<PlayerController>() is not { Body: { } body } ) return;
		body.Velocity += far * 5;
	}

	// ---- while another one strikes ----

	static readonly string[] Steps = { "Fwd", "Fwd_Left_45", "Left_90", "Bwd_Left_135", "Bwd", "Bwd_Right_135", "Right_90", "Fwd_Right_45" };

	/// <summary>
	/// Steps to its place on the ring round whom they fight while another one strikes, facing them all the while, in the single steps Catalyst has for
	/// that (Fine_Movement). Done when it is there; failed once it no longer faces them (the move action's 0.2).
	/// </summary>
	int Reposition( Vector3 there )
	{
		if ( enemy is null || !Facing( 0.2f ) || MathF.Abs( (Coordinator?.Rules?.Ring ?? 4) - Flat ) > (Coordinator?.Rules?.RingTries ?? 10) ) { pace = null; return Fails; } var to = (there - WorldPosition).WithZ( 0 ); if ( to.Length < 0.7f * Metre ) { pace = null; return Ok; }
		// The game's move has no time limit: it ends there, or fails as above. Whether it goes in the single steps or at a run is the animation's
		// (AI.FineMovementEnabled, written by the melee manager - when is not traced): ours, at a run while farther from whom it fights than the melee
		// settings' FineMovementMaxDistance (no reader of that setting found in the code).
		if ( Flat > Melee( "FineMovementMaxDistance", 5 ) && to.Length > 1.2f * Metre ) { pace = "Run"; facesEnemy = true; return GoTo( there, 0.6f * Metre ) ? Busy : Fails; }
		pace = null;
		float course = Around( Rotation.LookAt( to ).Yaw() - WorldRotation.Yaw() ); int step = ((int)MathF.Round( course / 45 ) + 8) % 8;
		if ( Find( "Fine_Movement_" + Steps[step] ) is not { } clip ) return Fails; Act( clip, Towards( enemy ) ); return Busy;
	}

	// ---- being struck ----

	/// <summary>A blow puts it into a fighting stance if it was dealt by somebody it may fight. Otherwise it goes back to what it was doing, as in Catalyst (user, 2026-12-17).</summary>
	void Roused( IDamageable.DamageEvent e ) { if ( enemy.IsValid() || e.Instigator.IsValid() && !Spared( e.Instigator.Root ) && GetDisposition( e.Instigator.Root ) != Disposition.Friendly ) fighting = true; }

	bool stumbles; float stumbled; Vector3 thrown; readonly List<float> shrugs = new(); string shrugged; float gathered; TimeSince sinceHurt = 100;

	/// <summary>
	/// A blow sends it stumbling away from whoever dealt it, a few steps, several, or a long way. What a blow of Faith's is in s&amp;box's
	/// damage is ours (see EnemyLoader.Blow). How far it goes, and after how many of a kind it has enough of it, is the game's for each of them.
	/// Of the ways to stumble it takes the one that sets off away from them with the least turning.
	/// </summary>
	void Struck( IDamageable.DamageEvent e )
	{
		if ( kind is null || last ) return; if ( sinceHurt > 0.6f ) gathered = 0; sinceHurt = 0; gathered += e.AcceptedDamage;
		var origin = e.DamageInfo.Origin.IsNearZeroLength ? e.Instigator.IsValid() ? e.Instigator.WorldPosition : WorldPosition + WorldRotation.Forward * 50 : e.DamageInfo.Origin; var from = (origin - WorldPosition).WithZ( 0 );
		if ( kind.Worn.Count > 0 && e.AcceptedDamage > 0 && !e.DamageInfo.Position.IsNearZeroLength && Part( Meets( e.DamageInfo.Position, origin ) ).Zone == 0 ) HelmetLeft -= e.AcceptedDamage;
		if ( kind.Cracks.Count > 0 && e.AcceptedDamage > 0 && Part( Meets( e.DamageInfo.Position, origin ) ).Zone is 2 or 3 ) ChestLeft -= e.AcceptedDamage;
		if ( from.Length < 2.5f * Metre && from.Length > 1 && e.AcceptedDamage > 0 && !e.DamageInfo.Tags.Has( "bullet" ) ) Felt( Meets( e.DamageInfo.Position, origin ), -from.Normal, e.AcceptedDamage >= EnemyLoader.Blow, Health < 1, Out( e, true ) > 4 ); else if ( e.AcceptedDamage > 0 && e.DamageInfo.Tags.Has( "bullet" ) && Health >= 1 ) Shout( Meets( e.DamageInfo.Position, origin ), -from.Normal );
		thrown = -from.Normal * Math.Clamp( gathered / EnemyLoader.Blow, 0.3f, 3 ) * 2 * Metre;
		Jolt( e.DamageInfo.Position, -from, Math.Clamp( e.AcceptedDamage / EnemyLoader.Blow, 0.3f, 2 ) * 1.5f ); bool dead = Health < 1; int attack = Out( e, from.Length < 2.5f * Metre ); bool behind = MathF.Abs( Around( Rotation.LookAt( from ).Yaw() - WorldRotation.Yaw() ) ) > 90; string size = attack < 0 ? null : kind.StumbleOf( attack, behind ) switch { 0 => "Step", 1 => "Short", _ => "Long" }; if ( dead ) size ??= "Step"; if ( size is null || from.Length < 1 || IsAirborne ) return;
		// Every blow counts, also one that meets it stumbling, or nobody would ever have had enough: after so many of a kind it strikes back.
		// a good move throws the aim of those who shoot, and blows are moves, too
		if ( attack >= 0 && e.Instigator.IsValid() && e.Instigator.Root.GetComponentInChildren<PlayerController>() is { } by1 && by1.IsValid() && !e.DamageInfo.Tags.Has( "bullet" ) && from.Length < 2.5f * Metre ) { var dodges = Scene.GetSystem<CatalystDodges>(); dodges?.Did( by1, attack == 0 ? "MeleeComboAttack" : $"MeleeFlowAttack:{attack}" ); }
		if ( attack == 0 && !dead && Lightly( e, from ) ) return; string sort = kind.ClassOf( attack ); if ( sort != shrugged || Time.Now - shrugs.LastOrDefault( -100 ) > kind.ForgetsBlows ) shrugs.Clear(); shrugged = sort; bool once = shrugs.Count == 0 || Time.Now - shrugs[^1] > 0.15f, enough = shrugs.Count >= kind.Endures( attack ) && !dead; if ( once ) shrugs.Add( Time.Now );       // what comes in many pieces at once is one
		if ( enough && !behind && !lost && !e.DamageInfo.Tags.Has( "bullet" ) && Counters( e, from ) ) { shrugs.Clear(); return; }
		// nothing knocks him out of this stretch of a blow (Ai.InvulnerableToAttacks)
		if ( !dead && one is not null && clipMoves && Within( "Unmoved" ) ) return;
		// every new blow makes it stumble anew, but what comes in many pieces at once is one
		if ( stumbles && !once && gathered <= stumbled * 1.8f ) return;
		if ( enough ) size = kind.FedUp switch { 0 => "Step", 1 => "Short", _ => "Long" };
		float to = Rotation.LookAt( from ).Yaw(), least = float.MaxValue, starts = 0; MotionClip clip = null;
		foreach ( var way in family == "Sentinel" && size != "Long" ? new[] { "Bwd", "Fwd" } : ["Bwd", "Fwd", "Left", "Right"] )
			if ( clips.GetValueOrDefault( $"Melee_Move_Attack_Stand_{way}_{size}_{family}_Enemy_Stumble" ) is { } c ) { float yaw = to + 180 - c.SetsOff * Degrees, turn = MathF.Abs( Around( yaw - WorldRotation.Yaw() ) ); if ( turn < least - 1 ) (least, starts, clip) = (turn, yaw, c); }
		if ( dead && Ends( from.Length / Metre, to, size ) is { } end ) (clip, starts) = end;
		if ( clip is null ) return; Roused( e ); Abandon(); pace = null; Set( clip, starts, dead ? null : to ); stumbles = true; stumbled = gathered; thrower = e.Instigator;
	}

	/// <summary>
	/// It has had enough: one step back, and out of that its own blow (StumbleBatonDatabase has those for a Protector, with his baton, and for a
	/// Shock Protector). In the middle of a stumble it strikes at once (AI.ImmediateCounter). That this is what becomes of having had enough is our
	/// reading. A Sentinel has only the quick one, two blows with bare hands.
	/// </summary>
	/// <summary>
	/// A light blow from in front does not send it stumbling. It takes one after the other, each in its own way as in Faith's combinations, and
	/// blocks the last and shoves them away. From behind, or in the middle of something else, it is as any blow.
	/// </summary>
	bool Lightly( IDamageable.DamageEvent e, Vector3 from )
	{
		float to = Rotation.LookAt( from ).Yaw(); if ( MathF.Abs( Around( to - WorldRotation.Yaw() ) ) > 90 || stumbles || last || IsAirborne ) return false; string whose = arms is not null && clips.ContainsKey( arms + "_Light_0" ) ? arms : family;
		// A gunman has two rows of them, and takes the one or the other.
		if ( Time.Now - lightLast < 0.12f ) return true; lights = Time.Now - lightLast < 1.6f ? lights + 1 : 0; lightLast = Time.Now; if ( lights == 0 ) lightRow = Game.Random.Float() < 0.5f && clips.ContainsKey( whose + "_Light2_0" ) ? "_Light2_" : "_Light_"; if ( !clips.TryGetValue( $"{whose}{lightRow}{lights}", out var clip ) ) { lights = 0; if ( !clips.TryGetValue( whose + "_Light_0", out clip ) ) return false; }
		Roused( e ); Abandon(); pace = null; Set( clip, to, to ); return true;
	}
	int lights; float lightLast = -100; string lightRow = "_Light_";

	/// <summary>The shove at the end of a block: it costs nothing, but there is room between them again.</summary>
	void Shoves() { foreach ( var who in Others().Append( enemy ).Where( w => w.IsValid() ).Distinct().ToList() ) { var to = (who.WorldPosition - WorldPosition).WithZ( 0 ); if ( to.Length < 1.6f * Metre && Vector3.GetAngle( WorldRotation.Forward, to ) < 60 && who.GetComponentInChildren<PlayerController>().IsValid() && !Spared( who ) ) Shove( who, to.Normal * 2 * Metre ); } }

	/// <summary>
	/// What they were doing when they struck it. Faith's moves are the game's measure for how a blow sends somebody stumbling; of a player it
	/// can be told whether he stands, runs, ducks or is in the air. Anything else counts by how hard it is (ours).
	/// </summary>
	int Out( IDamageable.DamageEvent e, bool near )
	{
		float blows = gathered / EnemyLoader.Blow; if ( near && e.AcceptedDamage >= EnemyLoader.Blow * 0.08f && e.AcceptedDamage < EnemyLoader.Blow * 0.95f && !e.DamageInfo.Tags.Has( "bullet" ) && e.Instigator.IsValid() && e.Instigator.Root.GetComponentInChildren<PlayerController>().IsValid() ) return 0;
		if ( blows < 0.4f ) return -1;
		if ( near && !e.DamageInfo.Tags.Has( "bullet" ) && e.Instigator.IsValid() && e.Instigator.Root.GetComponentInChildren<PlayerController>() is { } p && p.IsValid() )
		{
			float flat = p.Velocity.WithZ( 0 ).Length; bool runs = flat > p.WalkSpeed * 1.2f;
			if ( !p.IsOnGround ) return p.WorldPosition.z - WorldPosition.z > 0.9f * Metre && p.Velocity.z < 0 ? EnemyKind.FromAbove : runs ? EnemyKind.RunJump : EnemyKind.Jump;
			return p.IsDucking ? runs ? EnemyKind.SlideKick : EnemyKind.Crouch : runs ? EnemyKind.Run : EnemyKind.Stand;
		}
		return blows >= 2.5f ? EnemyKind.Far : blows >= 1 ? EnemyKind.Thrown : EnemyKind.Stand;
	}

	bool Counters( IDamageable.DamageEvent e, Vector3 from )
	{
		bool at1 = stumbles; var node = kind.Brain.Nodes.FirstOrDefault( n => n.Kind == "MeleeAttack" && n.Settings is not null );
		// the quick one is for out of a stumble, and the glove has to be charged for it; whoever lacks one of the two takes the other
		var quick = EnemyClips.Answer( kind.Type ) is { } named && (arms is null || Charge == Charged) ? clips.GetValueOrDefault( named ) : null; var slow = clips.GetValueOrDefault( EnemyClips.Counter( family, arms ) ); var answer = at1 ? quick ?? slow : slow ?? quick;
		if ( clipMoves && blow || last || answer is not { Swings.Count: > 0 } clip || !Armed || from.Length > 3 * Metre || e.Instigator is not { } who || !who.IsValid() || Spared( who.Root ) ) return false;
		float to = Rotation.LookAt( from ).Yaw(); fighting = true; Abandon(); pace = null; if ( enemy is null ) Meet( who.Root ); if ( !clip.Name.Contains( "_Stumble" ) ) { Strike( clip, node, to ); return true; } Set( clip, to, to ); stumbles = blow = true; stumbled = gathered; thrower = e.Instigator; struck.Clear(); swing = 0; swingFrom = 0; yawAim = yawTo; struckLast = 0;
		damage = Hurts; return true;
	}

	/// <summary>
	/// How it goes down from its last blow, and which way it looks at the beginning of that. Within reach that is as from one of Faith's
	/// kicks, from in front or from behind; from farther off it has been shot.
	/// </summary>
	(MotionClip Clip, float Yaw)? Ends( float far, float to, string size )
	{
		bool behind = MathF.Abs( Around( to - WorldRotation.Yaw() ) ) > 90; List<MotionClip> ways;
		if ( far < 2.5f ) ways = new[] { "Up", "Left", "Right" }.Select( w => clips.GetValueOrDefault( $"{family}_Stand_MoveAttack_{(behind ? "FromBehind_" : "")}{w}_Takedown_Master" ) ).Where( c => c is not null ).ToList();
		else ways = new[] { behind ? "Death_Stand_Back_Body_Shotgun" : size == "Long" ? "Death_Stand_Front_Body_Shotgun" : "DeathStandChest" }.Select( n => clips.GetValueOrDefault( n ) ).Where( c => c is not null ).ToList();
		return ways.Count == 0 ? null : Game.Random.FromList( ways ) is var c ? (c, to + (behind ? 180 : 0) + c.Faces * Degrees) : null;
	}

	// ---- running into things ----

	// What it costs, whether somebody dies of it and which animation that makes is all in the game's data: the settings of its kind
	// (AI.Setting.StumblWallDamage ...), its tables AI.CollisionEnemy and AI.CollisionEnviroment, and the marks in the animations, at
	// which the blow counts, the weapon drops and the body goes limp.
	readonly Dictionary<string, float> costs = new(); GameObject thrower; CatalystEnemy with; bool bumped, last;
	float Costs( string what ) => costs.GetValueOrDefault( "AI.Setting." + what );
	bool Kills( float blows ) => blows > 0 && Health - blows * EnemyLoader.Blow < 1;

	/// <summary>Takes so many of Faith's blows from what it has run into; whoever sent it there has done it.</summary>
	void Bump( float blows )
	{
		if ( blows <= 0 || Health < 1 ) return; bumped = true;
		try { ((IDamageable)this).OnDamage( new DamageInfo( MathF.Min( blows * EnemyLoader.Blow, Health + 1 ), thrower.IsValid() ? thrower : null, null ) { Origin = WorldPosition, Position = WorldPosition + Vector3.Up * Metre } ); } finally { bumped = false; }
	}

	/// <summary>One of the marks in what it plays has been reached.</summary>
	void Marked( ClipMoment m )
	{
		// a paired attack's blow (the master's DamageTag): what Faith's attack takes, unless it is a takedown, which ends it at its end or its ragdoll mark
		if ( m.Name == "Damage" && pairing ) { if ( !last && pairHp > 0 ) Bump( pairHp ); pairHp = 0; return; }
		if ( m.Name == "AI_Baton_Extend" ) Armed = true; else if ( m.Name is "PushShove" or "PushThrow" && Clip?.Contains( "_Light" ) == true ) Shoves();
		else if ( m.Name == "AI.Query.CollisionDamage.World" ) Bump( Costs( "StumblWallDamage" ) );
		// AI.Query.CollisionDamage.Hard.Instigator: AI.Setting.StumblAIVsAI.Instigator.HardDamage
		else if ( m.Name.StartsWith( "AI.Query.CollisionDamage." ) && m.Name.Split( '.' ) is { Length: 5 } parts ) Bump( Costs( $"StumblAIVsAI.{parts[4]}.{parts[3]}Damage" ) );
		else if ( m.Name is "AI.Query.Suicide" or "AI.Query.KillCollidedAI" && last ) Bump( float.MaxValue );
		else if ( m.Name == "Ragdoll" && last ) Bump( float.MaxValue );
		// a landing that is the end of them (Loco_LandDeadlyHardLightSeq, Falling_FWD_LandingHardDeathSeq): ten thousand of the damage of a fall
		else if ( m.Name == "Query.Damage.DeathFall" ) Bump( float.MaxValue );
	}

	/// <summary>Whether it is in a stretch the game has marked so.</summary>
	bool Within( string stretch ) => one.Moments.Any( m => m.Name == stretch && at >= m.At && at <= m.At + m.For );

	/// <summary>What can break does so under somebody who is thrown into it (PamDestructionEntity: a hundred damage, once a second). True if it is gone.</summary>
	bool Smashes( SceneTraceResult hit )
	{
		if ( smashed < 1 || !hit.GameObject.IsValid() || hit.GameObject.GetComponentInParent<Prop>() is not { Health: > 0 } thing || !thing.IsValid() ) return false; smashed = 0;
		((IDamageable)thing).OnDamage( new DamageInfo( 100, thrower.IsValid() ? thrower : GameObject, GameObject ) { Origin = WorldPosition, Position = hit.HitPosition } ); return !thing.IsValid() || thing.Health <= 0;
	}
	TimeSince smashed = 100;

	/// <summary>Against a wall, backwards or forwards, straight or with a shoulder first, and down along it if that is the end.</summary>
	void IntoWall( SceneTraceResult hit )
	{
		var out1 = hit.Normal.WithZ( 0 ).Normal; float wall = Rotation.LookAt( out1 ).Yaw(); bool back = Vector3.Dot( Rotation.FromYaw( course ).Forward, out1 ) > 0, dies = Kills( Costs( "StumblWallDamage" ) );
		float askew = Around( course - wall - (back ? 0 : 180) ); string way = back ? "Bwd" : "Fwd", side = back == askew > 0 ? "Left" : "Right";
		// the game's table has the straight ones and those for a shoulder; from which angle on that is, is ours
		string what = dies ? $"{(MathF.Abs( askew ) < 10 ? Game.Random.Float() < 0.5f ? "Left" : "Right" : side)}_Death" : MathF.Abs( askew ) > 25 ? side : Game.Random.Float() < 0.5f ? "Light" : null;
		var clip = Find( what is null ? $"Wall_Collision_{way}" : $"Wall_Collision_{way}_{what}" ) ?? Find( $"Wall_Collision_{way}_Light" ); if ( clip is null ) return;
		float off = Vector3.Dot( WorldPosition - hit.EndPosition, out1 ) / Metre + 0.3f; Set( clip, wall + clip.Faces * Degrees, null, WorldPosition + out1 * (clip.Place.Z - clip.Wall - off) * Metre ); last = dies;
	}

	/// <summary>
	/// Into one of its own, who is knocked about by that as well. Both play their part of one scene: the one who came stumbling is moved to
	/// where he has to be for it, and the other one turns to him (EnemyVsEnemyBackwardAlignmentDriver).
	/// </summary>
	bool IntoMate( Vector3 by )
	{
		if ( !Within( "Collision" ) || by.WithZ( 0 ) is not { Length: > 0.01f } step ) return false; var way = step.Normal;
		foreach ( var mate in Scene.GetAllComponents<CatalystEnemy>() )
		{
			if ( mate == this || mate.kind is null || mate.Health < 1 || mate.last || mate.IsAirborne || mate.with.IsValid() ) continue;
			var to = (mate.WorldPosition - WorldPosition) / Metre; if ( MathF.Abs( to.z ) > 0.6f ) continue; to = to.WithZ( 0 ); float ahead = Vector3.Dot( to, way ); if ( ahead < 0 || ahead > 1 || (to - way * ahead).Length > 0.55f ) continue;
			string hard = Within( "Character.Collision.Hard" ) ? "Hard" : "Soft", dir = Vector3.Dot( Rotation.FromYaw( course ).Forward, way ) < 0 ? "Backward" : "Forward";
			bool dies = Kills( Costs( $"StumblAIVsAI.Instigator.{hard}Damage" ) ), too = mate.Kills( mate.Costs( $"StumblAIVsAI.Victim.{hard}Damage" ) );
			string scene = $"EnemyCollision_{family}_On_{mate.family}{(dies ? too ? "_Death" : "_DeathToMaster" : too ? "" : "_Light")}_{dir}";
			string other1 = scene[..scene.LastIndexOf( '_' )] + "_V2" + scene[scene.LastIndexOf( '_' )..]; if ( Game.Random.Float() < 0.5f && clips.ContainsKey( other1 + "_Master" ) && mate.clips.ContainsKey( other1 + "_Slave" ) ) scene = other1;
			if ( clips.GetValueOrDefault( scene + "_Master" ) is not { } mine || mate.clips.GetValueOrDefault( scene + "_Slave" ) is not { } theirs ) continue;
			float axis = course - mine.Faces * Degrees; var apart = mine.Place - theirs.Place; var who = thrower;
			Set( mine, course, null, mate.WorldPosition + Rotation.FromYaw( axis ) * new Vector3( apart.Z, apart.X, 0 ) * Metre ); last = dies; with = mate;
			mate.Abandon(); mate.pace = null; mate.Set( theirs, axis + theirs.Faces * Degrees ); mate.last = too; mate.with = this; mate.thrower = who;
			return true;
		}
		return false;
	}

	// ---- going by the clip ----

	float stretch = 1; Vector3 goes;

	void Travel( float before )
	{
		var by = Rotation.FromYaw( course ) * Step( one, before, at ) * Metre * stretch + slide * ((MathF.Min( at, Settles ) - MathF.Min( before, Settles )) / Settles) + (blow ? WorldRotation.Forward * lunge * Metre * Time.Delta : default); if ( by.Length < 0.01f ) return;
		goes = by / MathF.Max( Time.Delta, 0.001f ); if ( onward ) going = goes.WithZ( 0 ); held += Time.Delta; if ( stumbles && IntoMate( by ) ) return;
		if ( blow && enemy.IsValid() && Flat < 0.8f && Vector3.Dot( by, enemy.WorldPosition - WorldPosition ) > 0 ) return;

		var ran = Ahead( by, 0.3f );
		if ( ran.Hit )
		{
			bool wall = MathF.Abs( ran.Normal.z ) < 0.4f && !ran.GameObject.Root.GetComponent<BaseNpc>().IsValid() && !ran.GameObject.Root.GetComponentInChildren<PlayerController>().IsValid();
			// The game has a stretch marked for it. It also counts after that as long as it is going fast, or it would stumble on against the
			// wall (ours). Not if it only brushes along it.
			if ( stumbles && lunge <= 0 && wall && (Within( "CollisionWorld" ) || goes.Length > 1.2f * Metre) && Vector3.Dot( by.Normal, ran.Normal ) < -0.4f ) { if ( !Smashes( ran ) ) IntoWall( ran ); return; }
			by = by.SubtractDirection( ran.Normal.WithZ( 0 ).Normal ); if ( Ahead( by, 0.3f ).Hit ) return;
		}

		var next = WorldPosition + by; var floor = Floor( next );
		bool tips = blow && goes.Length > 1.2f * Metre && !Floor( next + by.Normal * 0.2f * Metre ).Hit; if ( floor.Hit && !tips ) { held = 0; Stand( next, floor ); return; }
		// Nothing under the next step: of its own will it does not take it, but a stumble goes over the edge, and so does a blow that was meant for
		// somebody who is no longer there (user, 2026-12-17): that one as soon as its weight is out there.
		if ( !stumbles && !blow ) return; if ( blow && enemy.IsValid() ) thrower = enemy;
		string way = Vector3.Dot( by, WorldRotation.Forward ) < 0 ? "Bwd" : "Fwd"; var speed = by / MathF.Max( Time.Delta, 0.001f ); bool stumbled = stumbles; Done(); doing = null;
		// a stumble tips over the edge as it falls (CatalystEnemy.Falls)
		WorldPosition = next; slips = tips ? 0.3f : 0; Throw( speed.ClampLength( 1.5f * Metre, 5 * Metre ) ); if ( !stumbled || !Tip( way, next ) ) Sent( way, next );
	}

	// ---- its end ----

	// Catalyst's bodies part from their animation the moment they die, with the speed they have, and their joints go on acting it out: the
	// wall they slide down, the stumble they were sent into. That is CatalystCorpse's; here it only lets go.
	protected override GameObject CreateRagdoll()
	{
		Mourned(); var killer = hurtBy.IsValid() ? hurtBy : thrower.IsValid() ? thrower.Root : null; Coordinator?.Leaves( this, true, killer is not null && !Spared( killer ) ? killer : null ); Group = null; var speed = clipMoves && at > 0.05f ? goes : (sinceHurt < 0.2f ? thrown.ClampLength( 3 * Metre ) : default); limp = IsAirborne || !clipMoves;
		// what it had of a body goes on as it was, part for part; only a blow it has not felt yet comes on top
		ended = (WorldPosition, course - (clipMoves && one is not null ? one.TurnAt( at ) * Degrees : 0)); if ( clipMoves && at <= 0 ) ended.Yaw = yawFrom;
		var had = (parts?.Parts ?? []).Where( p => p.Body.IsValid() ).ToDictionary( p => p.Bone.Index, p => (p.Body.Velocity, p.Body.AngularVelocity) ); if ( clipMoves && at > 0.05f && had.Count > 0 ) speed = default;
		// in the air with no body of its own to say how fast it went (CatalystEnemy.Living): as fast as it fell
		if ( IsAirborne && had.Count == 0 ) speed += drop;
		// dead in the middle of a fall, which the game goes on with: the landing it ends in, if that is a death of its own on the floor (CatalystCorpse)
		fallsInto = fall == Falls.No ? null : (fall == Falls.Drops ? Chosen( EnemyClips.Lands, metres: deep ) : Chosen( EnemyClips.Hits, landsDoomed || doomed )) is { } landing && landing.Moments.Any( m => m.Name == "Ragdoll" ) ? landing : null;
		var body = base.CreateRagdoll(); Disembody(); if ( !body.IsValid() || Renderer.GetComponent<ModelPhysics>() is not { } doll ) return body;
		// players are not held up by the dead, nor push them about (user, 2026-12-19)
		CatalystEffects.Passes( Renderer.GameObject ); if ( body != Renderer.GameObject ) CatalystEffects.Passes( body );
		foreach ( var part in doll.Bodies ) if ( part.Component.IsValid() ) { var (goes1, spins) = had.GetValueOrDefault( part.Bone ); part.Component.Velocity = goes1 + speed; part.Component.AngularVelocity = spins; }
		return body;
	}
	bool limp; (Vector3 Place, float Yaw) ended; MotionClip fallsInto;

	/// <summary>The hand opens: on every machine what it held falls by itself, as debris does.</summary>
	protected override void OnDestroy()
	{
		base.OnDestroy(); Disembody(); if ( Group is not null ) { Coordinator?.Leaves( this, false, null ); Group = null; } if ( !GameObject.IsValid() || !GameObject.Tags.Has( "ragdoll" ) ) { mouth?.Stop(); return; }
		if ( echo.IsValid() ) echo.Ends(); Bursts(); Dims1();
		LastHeard(); LetGo(); if ( !Renderer.IsValid() || !Renderer.SceneModel.IsValid() ) return;
		// it may have been sent into a stumble by the blow it died of, and that has not been shown yet
		Shows(); var (host, ears, hips) = (heardOf, Ears, From( "Hips" ));
		bool silent = Silent; CatalystCorpse.Begin( Renderer, Clip is null ? null : (moves ?? clips)?.GetValueOrDefault( Clip ), EnemyClips.Muscles( family ?? EnemyClips.Family( Template ?? "" ) ), limp, clipMoves ? at : Renderer.Sequence.Time, ended == default ? WorldPosition : ended.Place, ended == default ? WorldRotation.Yaw() : ended.Yaw, fast => { if ( !silent ) ears?.Play( host, CharacterSounds.RagdollFall, SoundGraph.Start, hips, 0, fast, null, true ); }, m => { if ( !silent ) Sounds( ears, host, hips, m ); }, fallsInto, kind?.TimeForCorpse ?? float.MaxValue, kind?.CorpseKeyframed == true );
	}

	void LetGo()
	{
		if ( !Weapon.IsValid() || !Weapon.Enabled || Scene is null || !Scene.IsValid() ) return;
		var held = Weapon; using ( Scene.Push() )
		{
			var go = new GameObject( true, held.GameObject.Name ) { WorldTransform = held.WorldTransform, NetworkMode = NetworkMode.Never }; CatalystEffects.LetBy( go );
			go.AddComponent<ModelRenderer>().Model = held.Model;
			var box = go.AddComponent<BoxCollider>(); var bounds = MeshSetModelLoader.Size( held.Model ); box.Center = bounds.Center; box.Scale = Vector3.Max( bounds.Size, 1 );
			go.AddComponent<Rigidbody>().MassOverride = 5; var lies = go.AddComponent<CatalystDropped>(); lies.Host = heardOf ?? mount; lies.Of = GameObject;
		}
		held.Enabled = false; foreach ( var l in gunLamps ) if ( l.IsValid() ) l.DestroyGameObject(); gunLamps.Clear();
	}

	// ---- Faith's paired attacks (COMBAT_MAP 2b/2c) ----

	/// <summary>
	/// Its animatable id's stand-in. The game's id is its slot in the ANT world and that slot's generation (index | generation << 16), fixed at
	/// spawn; the enemies' combo rows are picked by it (RandomComboChooserInteger = (id mod 3) mod 2). Ours: the order they are made in.
	/// </summary>
	public int AntId => antId != 0 ? antId : antId = System.Threading.Interlocked.Increment( ref antIds );
	int antId; static int antIds = 0x10000;

	/// <summary>Its health in the game's HP (Character.Health): what the melee tables and the kernel's combo rules count in.</summary>
	public float AntHealth => Health / EnemyLoader.Blow;

	/// <summary>The game's Ai.Archetype of it (Sentinel 0, Enforcer 1, the Protector kinds 2 to 4).</summary>
	public int AntArchetype => Archetype;

	/// <summary>HP one of Faith's paired attacks takes of it (its damage maps), and whether that is all it has left (FutureDamage.IsFatalAttack).</summary>
	public (float Hp, bool Fatal) MeleeDamage( int damageType, int hitKind, bool power, bool inFlow )
	{
		float hp = kind?.MeleeHp( damageType, hitKind, power, inFlow ) ?? 0; return (hp, hp > 0 && hp >= AntHealth);
	}

	/// <summary>Whether Faith's attack search can take it: alive and not kept out of disarming (the query's filters: Enemy, !IsDead, !AI.DisableDisarm).</summary>
	public bool Attackable => Health > 0 && kind is not null && clips is not null;

	bool pairing; float pairHp;
	/// <summary>Whether it is in one of Faith's pairs (Character.IsInAttack while its attack nodes play), and the kind of the pair's node (0 flow, 1 move, 2 combo).</summary>
	public bool Pairing => pairing; public int PairKind;
	/// <summary>Its integer game states the melee choosers write back (Combo.BlockCounter.Integer ...).</summary>
	public readonly Dictionary<string, int> AntInts = new();
	/// <summary>
	/// The combo states its kernel (922c0800 510-573) takes when an attack begins and keeps while it is in one: Combo.WillResultInTakedown =
	/// health <= the attack's damage (or 0 x damage >= health), HitsUntilTakedown = ceil(health / damage), HealthInteger = ceil(health),
	/// AI_ComboBlockStep = (stun-vulnerable or a takedown) ? 0 : 1 (no stun is built: the takedown alone), Combo.BlockCounter.Integer by its
	/// archetype (L674: Sentinel 1 for damage types 3, 6, 8, 9, 12-16 else 0; Enforcer 1; Protector 1; 3: 1 if vulnerable to a combo chain
	/// (no stun: 0); 4: 1; otherwise 1000), Combo.HitsBeforeBlock 0.
	/// </summary>
	public (bool Takedown, float HitsUntil, float HealthInt, int BlockStep, int BlockCounter) ComboStates( float damage, int damageType )
	{
		if ( pairing && comboCache is { } kept ) return kept;
		float h = AntHealth, a = MathF.Max( damage, 1e-3f ); bool takedown = 0 * a >= h || h <= a;
		int counter = AntArchetype switch { 0 => damageType is 3 or 6 or 8 or 9 or (>= 12 and <= 16) ? 1 : 0, 1 => 1, 2 => 1, 3 => 0, 4 => 1, _ => 1000 };
		comboCache = (takedown, MathF.Ceiling( h / a ), MathF.Ceiling( h ), takedown ? 0 : 1, counter); AntInts["Combo.BlockCounter.Integer"] = counter;
		return comboCache.Value;
	}
	(bool, float, float, int, int)? comboCache;

	/// <summary>
	/// Faith has begun a pair on it: its half ("Pair_{key}_Master") from the tick she came in at, facing as it does (the alignment moves only her:
	/// FacingMasterRatio 0, TranslationMasterRatio 0); its blow at the pair's damage mark, or at a takedown's end its death.
	/// </summary>
	public bool PairStruck( string pairKey, float entryTick, GameObject by, float hp, bool fatal )
	{
		if ( clips?.GetValueOrDefault( "Pair_" + pairKey + "_Master" ) is not { } half ) return false;
		if ( by.IsValid() ) { thrower = by; if ( enemy is null ) Meet( by ); }
		Abandon(); pace = null; Set( half, WorldRotation.Yaw() ); at = MathF.Max( entryTick / 60, 0 );
		pairing = true; pairHp = hp; last = fatal; fighting = true;
		return true;
	}
}
