using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Npcs;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Catalyst's brain, as its code runs it (ServerAIBrainComponent, the Pam states and actions, read on 2026-12-19; the facts are in
// C:\FrostbitePort\reference\ai_map, sections 1, 2 and 5). The tree is data (AiBrain); a state that wins it starts what it does in phases, each
// with one action; only when that action is done or has failed is the tree gone through again, so a state is not chosen anew every moment.
// What an action looks like in detail (the animations, the steps, which blow) is written anew here after the game's names and numbers.
public sealed partial class CatalystEnemy
{
	CatalystAiCoordinator Coordinator => Scene?.GetSystem<CatalystAiCoordinator>();

	/// <summary>The state it is in: a node of its tree that is something to do. Null for none.</summary>
	AiNode doing; TimeSince doingSince;
	/// <summary>Its phase, the phase after the action, and whether the state is over.</summary>
	int phase, next; bool finished;
	/// <summary>What it does for this phase (the game's action), run every frame until it says how it went. Busy, Ok (done), Fails.</summary>
	Func<int> action; int outcome = Ok; TimeSince phaseSince;
	const int Busy = 1, Ok = 2, Fails = 3;
	/// <summary>The tickets its tree asked for the last time it was gone through, and whether it got them.</summary>
	readonly List<(int Type, bool Got)> asked = new();
	/// <summary>Its state was given it by a ticket, which it has to keep asking for.</summary>
	bool byTicket;

	/// <summary>What it does is over: the tree is gone through again in this frame. For what ends a wait, such as a charge that is ready.</summary>
	void Rethink() { if ( outcome == Busy ) outcome = Ok; }

	/// <summary>It drops what it was doing at once: knocked about, or thrown into the air.</summary>
	void Abandon() { Leave(); doing = null; finished = false; action = null; outcome = Ok; }

	/// <summary>
	/// One frame of the brain (0x142C94060). With an action going: the state's update, then the action. Without one, or when it is over: the tree,
	/// the state it gives starts its next phase, and so on up to ten times in one frame while one is over at once (0x142C93510).
	/// </summary>
	void Brain()
	{
		Engagement(); Tracks();
		if ( outcome == Busy && doing is not null )
		{
			Updates(); if ( outcome == Busy ) Waits(); if ( outcome == Busy ) { outcome = action?.Invoke() ?? Ok; if ( outcome == Busy ) return; }
		}
		for ( int i = 0; i < 10; i++ )
		{
			if ( finished ) { Leave(); doing = null; finished = false; }
			asked.Clear(); byTicket = false; var chosen = Choose( kind.Brain.Root );
			if ( chosen != doing )
			{
				if ( chosen?.Kind is "Chase" or "MeleeAttack" or "RangedAttack" && doing?.Kind != chosen?.Kind ) Threatens();
				Leave(); doing = chosen; doingSince = 0; phase = next = 0; if ( doing is not null ) Enter();
			}
			else phase = next;
			action = null; outcome = Ok; if ( doing is null ) return;
			phaseSince = 0; Think( doing ); if ( doing is null ) return;
			if ( action is not null ) { outcome = action(); if ( outcome == Busy ) return; }
		}
	}

	// ---- the tree (node rules, section 1) ----

	AiNode Choose( AiNode n, int depth = 0 )
	{
		if ( n is null || depth > 64 ) return null;
		if ( n.IsState ) return CanRun( n, n == doing ) ? n : null;
		switch ( n.Kind )
		{
			case "InOrderSelector": case "OnFitnessSelector": foreach ( var c in n.Children ) if ( Choose( c, depth + 1 ) is { } found ) return found; return null;
			case "LogicSelector": case "Logic": return Choose( Asked( n ) ? n.True : n.False, depth + 1 );
			// what its blueprint's logic has set it to: by distance (ApproachFromAfar, 12 m), or as the data has it if nothing sets it
			case "BoolSelector": return Choose( (n.FarThan is { } far ? enemy is not null && (enemy.WorldPosition - WorldPosition).Length / Metre > far : n.Data.Get<bool>( "BoolValue" )) ? n.True : n.False, depth + 1 );
			// could that state begin now? Its own entry check, without beginning it
			case "PreCheck": return Choose( n.Checked is { } s && CanRun( s, s == doing ) ? n.True : n.False, depth + 1 );
			case "TicketSelector":
			{
				int type = (int)n.Number( "TicketType" ); bool got = Coordinator?.Ticket( this, type ) ?? true; asked.Add( (type, got) ); if ( !got ) return null;
				var found = Choose( n.Children.FirstOrDefault(), depth + 1 ); if ( found is not null && type == CatalystAiCoordinator.Attack ) byTicket = true; return found;
			}
			default: return null;
		}
	}

	/// <summary>The questions its tree asks (LogicSelector, PamAILogicNode).</summary>
	bool Asked( AiNode n )
	{
		float X = n.Number( "X" );
		switch ( n.Word( "PamLogic" ) ?? n.Word( "Logic" ) )
		{
			case "HasAnEnemy": return enemy is not null;
			case "IsOfType": return Is( n.Asks );
			case "IsMoreThanXAIOfTypeActive": case "IsMoreThanXAIOfTypeAlive": return Scene.GetAllComponents<CatalystEnemy>().Count( e => e.Thinks && e.Is( n.Asks ) ) > X;
			case "IsMoreThanXPercentOfTypeDead": return (Coordinator?.DeadOfType( this, n.Asks ) ?? 0) >= X;
			case "IsEngaged": return engaged;
			case "IsReadiedForAttack": return Readied && readyAgain;
			case "IsReadiedForMelee": return Armed;
			case "HadVisionOfEnemyTheLastXSec": return enemy is not null && sensed < X;
			case "IsInCloseQuarters": return Coordinator?.Closes( this ) == true;
			case "IsAnotherAIInCloseQuarters": return Coordinator?.AnotherCloses( this ) == true;
			// a guard area is given by the level (HasGuardArea, IsEnemyInGuardArea): nobody gives it one here
			default: return false;
		}
	}

	// ---- whether a state can run (each state's own check, section 2) ----

	bool CanRun( AiNode n, bool running )
	{
		switch ( n.Kind )
		{
			case "Idle": return true;
			// its weapon is not out yet (the ready component's flag)
			case "Deploy": return !Armed && enemy is not null;
			// Unconditionally, or after InactiveTimer doing nothing (Active) - only in a group with DieOfInactivity (0x1439A60D0, the flag from the group at
			// 0x1439A4C20): none of the city's own groups has it, nor ours. Death by falling fast (KillOnFastFalling) is the fall's (CatalystEnemy.Falls).
			case "Suicide": return n.Data.Get<bool>( "UnconditionalSuicide" ) || Group?.Rules.DiesOfInactivity == true && inactive > n.Number( "InactiveTimer", 90 );
			// off the map, barely moving, and the map not to be walked back to (section 2: barely moved, no way going on, the nearest point not reachable);
			// once going, it goes on (the stranded end is in it, see Run)
			case "FindNavmesh": return running || strays && lost && barelyMoved;
			case "Chase":
				if ( enemy is null || !TrackedValid || !Reachable() ) return false; if ( running ) return true;
				return !(Flat < n.Setting( "MinimumEngageDistance_XZ", 5 ) && MathF.Abs( Above ) < n.Setting( "MinimumEngageDistance_Y", 1.5f )) && Flat <= n.Setting( "MaximumEngageDistance", 50 );
			case "MeleeAttack":
				// Where no way leads it does nothing but look, also when somebody walks up to it (the user, 2026-12-18): no blow.
				if ( enemy is null || lost || !Armed || !TrackedValid || !(engaged || disengagedAt > Melee( "DisengageLength", 1.5f )) ) return false;
				return running ? InReach( n, n.Setting( "FailXZDistance", 15 ) ) : nextBlow && readyAgain && InReach( n, n.Setting( "IsApplicableXZDistance", 2 ) ) && Flat >= n.Setting( "MinimumXZDistance", 0 );
			// the gunman's close blow has no map condition (section 2), and off the map he uses it too (the user, 2026-12-19: AiRanged does that)
			case "MeleeDefense":
				if ( enemy is null ) return false; if ( running ) return InReach( n, n.Setting( "FailXZDistance", 4 ) );
				return nextBlow && defended > n.Setting( "Cooldown", 2 ) && InReach( n, n.Setting( "IsApplicableXZDistance", 2 ) );
			case "BackOff":
				if ( enemy is null || backOffFailed < 0.5f ) return false; if ( running ) return true;
				return Flat < n.Setting( "MinDistance", 2 ) && Facing( 0.25f );
			case "RepositionDuringMeleeInteraction":
				if ( enemy is null ) return false; if ( running ) return true;
				return repositioned > n.Setting( "Cooldown", 5 ) && attempted > 1 && MathF.Abs( (Coordinator?.Rules?.Ring ?? 4) - Flat ) <= (Coordinator?.Rules?.RingTries ?? 10) && Reachable();
			case "ChargeCrippler": return enemy is not null && Charge == 0 && Time.Now - charged > 0.5f;
			case "RangedAttack": return Shoots && enemy is not null && (enemy.WorldPosition - WorldPosition).Length / Metre <= MathF.Min( n.Setting( "MaxAllowedAttackDist", 85 ), Fires( "MaxDistance", 80 ) ) && sensed < n.Setting( "MaxAllowedTimeWithoutVision", 10 );
			case "FindGoodFiringPos": return Shoots && enemy is not null && (enemy.WorldPosition - WorldPosition).Length / Metre >= n.Setting( "MinAllowedDist", 8 ) && Reachable();
			case "Investigate": if ( noticedAt is null ) return false; if ( Time.Now - noticedWhen > n.Setting( "MaxInvestigateTime", 60 ) ) { noticedAt = null; return false; } return true;
			// level orders (Scripted with AIDirectives and action stations), guard and defend areas: nobody gives it any here
			default: return false;
		}
	}

	/// <summary>Whether whom it fights stands where an attack could begin, or go on: within so far, in front or behind (AIFacingAwayFromEnemy_ApplicableDistFactor), and not too high or low.</summary>
	bool InReach( AiNode attack, float reach ) => enemy is not null && Flat <= reach * (MathF.Abs( Around( Towards( enemy ) - WorldRotation.Yaw() ) ) > 90 ? attack.Setting( "AIFacingAwayFromEnemy_ApplicableDistFactor", 1 ) : 1) && Above <= attack.Setting( "IsApplicableAbove", 1.5f ) && -Above <= attack.Setting( "IsApplicableBelow", 0.5f );

	/// <summary>Whether it faces whom it fights at least so much (the dot of where it looks and where they are).</summary>
	bool Facing( float least ) => enemy is not null && Vector3.Dot( WorldRotation.Forward.WithZ( 0 ).Normal, (enemy.WorldPosition - WorldPosition).WithZ( 0 ).Normal ) >= least;

	TimeSince backOffFailed = 100, repositioned = 100, defended = 100; float charged = -100;

	// ---- entering and leaving ----

	void Enter()
	{
		switch ( doing.Kind )
		{
			// the weapon comes out (the client plays the ready animation): that clip has the body to itself to its end
			case "Deploy": if ( !Draws() ) Armed = true; break;
			case "ChargeCrippler": Charges(); break;
			// the coordinator ends it in its next frame with a blow of all its health, so that it dies as from any other (0x1439A7100, 0x1433785D0)
			case "Suicide": Coordinator?.Ends( this ); break;
		}
	}

	void Leave()
	{
		if ( doing is null ) return; action = null;
		switch ( doing.Kind )
		{
			case "RepositionDuringMeleeInteraction": SpreadingTo = null; break;
			case "MeleeDefense": defended = 0; break;
		}
		goal = null; rush = false;
	}

	/// <summary>A state's own update while its action goes on. Those that shoot are over as soon as they fight somebody else than when they began.</summary>
	void Updates()
	{
		if ( doing.Kind is "RangedAttack" or "FindGoodFiringPos" && enemy != startedOn ) { finished = true; outcome = Ok; }
		// A gunman's blow with the gun when somebody is right on him is the animation's reaction in the game (AI.ReactiveAttackContextDatabase), not
		// something its brain waits for: whatever he is doing ends as soon as it can be dealt, and his tree, which has it first, deals it (ours).
		else if ( doing.Kind != "MeleeDefense" && defence is { } d && CanRun( d, false ) ) outcome = Ok;
	}
	AiNode defence { get { if ( !defenceKnown ) { defenceKnown = true; defence1 = kind.Brain.Nodes.FirstOrDefault( n => n.Kind == "MeleeDefense" ); } return defence1; } }
	AiNode defence1; bool defenceKnown;
	GameObject startedOn;

	/// <summary>
	/// Whoever waits for a ticket goes on asking while it waits, and a ticket given to it ends the wait. In the game the coordinator tells the brain when it
	/// gives one; that the wait ends then is our reading. Whoever holds the ticket for its blow keeps asking for it while it goes for them.
	/// </summary>
	void Waits()
	{
		var c = Coordinator; if ( c is null ) return;
		// only what it was refused, and not given by another of its ticket selectors in the same look; a ticket it already holds and cannot use goes back
		if ( doing.Kind == "Idle" ) foreach ( var (type, got) in asked ) if ( !got && !asked.Contains( (type, true) ) && !c.Holds( this, type ) && c.Ticket( this, type ) ) { outcome = Ok; return; }
		if ( byTicket && doing.Kind == "MeleeAttack" && !blow && !swung && !c.Ticket( this, CatalystAiCoordinator.Attack ) ) outcome = Fails;
	}

	// ---- the phases (each state's think) ----

	void Think( AiNode n )
	{
		startedOn = phase == 0 ? enemy : startedOn;
		switch ( n.Kind )
		{
			case "Idle":
				if ( phase == 0 ) { Rest( n.Number( "IdleTime", 3 ), n.Data.Get<bool>( "FocusOnEnemy" ) ); next = 1; } else finished = true; break;
			case "Deploy": case "ChargeCrippler": finished = true; break;
			case "Suicide": Rest( 1, true ); next = 0; break;
			case "FindNavmesh":
			{
				// 0x1439A0AA0: over three seconds since its way last began on the map, and neither it nor that place in front of a player: it is put back there
				// (the Teleport action). Else, over thirty seconds: the coordinator ends it like the Suicide state (0x142C94020) - the stranded die so. Then it
				// waits RetryInterval and looks again.
				float off = Time.Now - snappedAt;
				if ( phase == 0 && off > 3 && snapped is { } onto && !Watched( WorldPosition ) && !Watched( onto ) ) { action = () => { Halt(); WorldPosition = onto; strays = lost = false; snappedAt = Time.Now; return Ok; }; next = 1; }
				else { if ( phase == 0 && off > 30 ) Coordinator?.Ends( this ); Rest( n.Number( "RetryInterval", 0.3f ), false ); next = 0; }
				break;
			}
			case "Chase":
				if ( phase == 0 ) { float within = n.Setting( "SuccessDistance", 3 ); action = () => Chasing( within ); next = 1; } else finished = true; break;
			case "MeleeAttack":
				if ( phase == 0 ) { swung = false; action = () => Attack( n ); next = 1; } else finished = true; break;
			case "BackOff":
				if ( phase != 0 ) { finished = true; break; }
				// straight away from them as far as BackOffDistance, on the map, 0.7 m short of that; none: it has failed, and does not try again for half a second
				if ( Away( n.Setting( "BackOffDistance", 2 ) ) is not { } to ) { backOffFailed = 0; finished = true; break; }
				action = () => Backing( to, 0.25f ); next = 1; break;
			case "RepositionDuringMeleeInteraction":
				if ( phase != 0 ) { finished = true; break; }
				if ( Coordinator?.Spread( this, at => Footing( at, Metre ) ) is not { } there ) { finished = true; break; }
				SpreadingTo = there; repositioned = 0; action = () => Reposition( there ); next = 1; break;
			case "RangedAttack": Ranged( n ); break;
			case "FindGoodFiringPos":
				if ( phase == 0 ) { float least = n.Setting( "MinAllowedDist", 8 ); action = () => Approach( least, "Run" ); next = 1; } else finished = true; break;
			case "MeleeDefense":
				if ( phase == 0 ) { Rest( n.Setting( "InitialWaitTime", 0 ), true ); next = 1; }
				else if ( phase == 1 ) { float lasts = n.Setting( "DefenseTime", 1 ); bool struck1 = false; action = () => { if ( !struck1 ) { struck1 = true; Defends( n ); } return phaseSince < lasts ? Busy : Ok; }; next = 3; }
				else finished = true;
				break;
			case "Investigate":
				if ( phase == 0 && noticedAt is { } at ) { action = () => Searches( at ); next = 1; } else { noticedAt = null; finished = true; } break;
			default: finished = true; break;
		}
	}

	/// <summary>Stands for so long (the Sleep action): turned to whom it fights if the state says so (FocusOnEnemy), else only while it has them in sight.</summary>
	void Rest( float seconds, bool focus )
	{
		if ( target is not null ) Halt(); goal = null; pace = null;
		action = () => { if ( target is not null ) Halt(); pace = null; facesEnemy = enemy is not null && (focus || sensed < 3); return phaseSince < seconds ? Busy : Ok; };
	}

	// ---- the actions ----

	/// <summary>
	/// After whom it fights (ChaseEnemy, 0x143979F00): to where its melee manager expects to meet them, a new way only when that has moved three metres
	/// from where it was going; done within SuccessDistance, failed when there is no whole way there or nowhere to go. As fast as the coordinator lets it.
	/// </summary>
	int Chasing( float within )
	{
		if ( enemy is null || tracked is not { } to ) return Fails; pace = Coordinator?.Pace( this ) ?? "Run"; facesEnemy = false;
		if ( (to - WorldPosition).WithZ( 0 ).Length / Metre <= within || Flat <= within ) return Ok;
		if ( goal is not { } g || g.Distance( to ) > 3 * Metre || !OnItsWay && nextPath ) { nextPath = 0.25f; goal = to; if ( !GoTo( to, within * 0.9f * Metre ) && !OnItsWay ) return Fails; }
		return Busy;
	}

	/// <summary>Nearer to whom it fights until within so far, with a way all the way (the engine's ChaseEnemy, to its target where it stands).</summary>
	int Approach( float within, string how )
	{
		if ( enemy is null ) return Fails; pace = how; facesEnemy = how == "Walk"; float far = (enemy.WorldPosition - WorldPosition).Length / Metre; if ( far <= within ) { if ( target is not null ) Halt(); pace = null; return Ok; }
		if ( nextPath || goal is null ) { nextPath = 0.5f; goal = enemy.WorldPosition; if ( !GoTo( goal.Value, within * 0.9f * Metre ) && !OnItsWay ) { pace = null; return Fails; } }
		return Busy;
	}

	/// <summary>A place straight away from whom it fights, so far, on the map, 0.7 m short of it (four tries, each shorter; how much shorter is ours).</summary>
	Vector3? Away( float far )
	{
		if ( enemy is null ) return null; var off = (WorldPosition - enemy.WorldPosition).WithZ( 0 ).Normal; if ( off.IsNearZeroLength ) off = -WorldRotation.Forward;
		for ( int i = 0; i < 4; i++ ) { float d = MathF.Max( far * (1 - i * 0.25f) - 0.7f, 0.5f ); if ( Footing( WorldPosition + off * d * Metre, 0.8f * Metre ) is { } g && g.Distance( enemy.WorldPosition ) > WorldPosition.Distance( enemy.WorldPosition ) ) return g; }
		return null;
	}

	/// <summary>Backwards to a place facing whom it fights (the move action with its facing check): failed as soon as it no longer faces them, done when it is there.</summary>
	int Backing( Vector3 to, float facing )
	{
		if ( enemy is null || !Facing( facing ) ) return Fails; pace = "Back"; facesEnemy = true;
		if ( (to - WorldPosition).WithZ( 0 ).Length < 0.3f * Metre ) { Halt(); pace = null; return Ok; }
		if ( goal is null ) { goal = to; if ( !GoTo( to, 0.2f * Metre ) ) return Fails; } else if ( !OnItsWay ) { pace = null; return Ok; }
		return Busy;
	}

	/// <summary>Goes and looks where it noticed something, the last stretch with its gun up; done when it is there, or when there is no way.</summary>
	int Searches( Vector3 at )
	{
		facesEnemy = false; float left = (at - WorldPosition).WithZ( 0 ).Length / Metre; pace = left > 10 ? "Run" : "Walk";
		if ( left < 2 ) { Halt(); pace = null; return Ok; }
		if ( nextPath || goal is null ) { nextPath = 0.5f; goal = at; if ( !GoTo( at, 1.5f * Metre ) && !OnItsWay ) { pace = null; return Fails; } }
		return Busy;
	}

	/// <summary>Its end, from the coordinator: a blow of all it has left, dealt by itself where it stands, through what every blow goes through (0x1433785D0).</summary>
	internal void Ends()
	{
		if ( Health < 1 ) return; bumped = true;
		try { ((IDamageable)this).OnDamage( new DamageInfo( Health + 1, GameObject, null ) { Origin = WorldPosition, Position = WorldPosition + Vector3.Up * Metre } ); } finally { bumped = false; }
	}

	// ---- the melee manager (section 5) ----

	/// <summary>Whether it is in a fight with them just now (IsEngaged), and since when; and when it last let them be.</summary>
	bool engaged; TimeSince disengagedAt = 100, checkedEngagement;
	/// <summary>Not before this may it attack: whom it fights has just been left with next to nothing (CriticalCooldown).</summary>
	TimeUntil readyAgain; bool wasLow;

	/// <summary>
	/// Every frame with somebody to fight and not engaged: engaged (0x143991CD0), all its timers anew. Once a second while engaged, after the grace period:
	/// it lets them be if it has been at it too long, or has not struck or hit for too long (MaxTimeAttacking, MaxTimeSinceLastAttackAttempt, ...Success).
	/// Whoever has just been left with next to nothing gets a break, and the tickets go back (the target's critical health).
	/// </summary>
	void Engagement()
	{
		if ( enemy is null ) { if ( engaged ) Disengage( false ); return; }
		if ( !engaged && lettingBe ) { engaged = true; engagedSince = attempted = landed = 0; checkedEngagement = 0; }
		if ( engaged && checkedEngagement > 1 && engagedSince > Melee( "AttackTicketGracePeriod", 0.5f ) )
		{
			checkedEngagement = 0; if ( engagedSince > Melee( "MaxTimeAttacking", 15 ) || attempted > Melee( "MaxTimeSinceLastAttackAttempt", 15 ) || landed > Melee( "MaxTimeSinceLastAttackSuccess", 8 ) ) Disengage( true );
		}
		// "winning" at thirty of a hundred or less (the user, 2026-12-17): the game's critical health
		bool low = HealthOf( enemy ) <= 30; if ( low && !wasLow ) { readyAgain = Melee( "CriticalCooldown", 2 ); Coordinator?.Release( this, CatalystAiCoordinator.Attack ); } wasLow = low;
	}

	/// <summary>
	/// Lets them be (0x143991A20, OnDisengagingEnemy). The data gives the tickets back and, after a random two to five seconds (the RandomDelay behind
	/// the event, 2026-12-17 audit), lets it take them on again; that it keeps away from them meanwhile is that pause.
	/// </summary>
	void Disengage( bool pause )
	{
		engaged = false; disengagedAt = 0; Coordinator?.Release( this, CatalystAiCoordinator.Attack ); Coordinator?.Release( this, CatalystAiCoordinator.Prepare );
		if ( pause ) { lettingBe = Game.Random.Float( 2, 5 ); engagedSince = -lettingBe; attempted = landed = -lettingBe; }
	}
	void LetBe() => Disengage( true );

	// ---- where it goes to meet them (the tracked target position) ----

	/// <summary>Where its melee manager expects to meet whom it fights, and how long ago it could last say so.</summary>
	Vector3? tracked; TimeSince lostTrack = 100; TimeUntil retrack;
	/// <summary>Whether it knows where to go: it still holds half a second after it could last say.</summary>
	bool TrackedValid => tracked is not null && lostTrack < 0.5f;

	/// <summary>
	/// The place to go after whom it fights (0x143999990): now and then, the sooner the nearer they are (how often is ours), the coordinator's meeting
	/// point, pulled back towards it a little (how much is ours), on the map within MaximumXZ/YNavmeshSnapDistance, with a way there and a clear line
	/// to them; else where they stand, put on the map the same way.
	/// </summary>
	void Tracks()
	{
		// while it lets them be (the data's pause after OnDisengagingEnemy) its melee manager has nobody to go after
		if ( enemy is null || !lettingBe ) { tracked = null; return; } if ( !retrack ) return; float flat = Flat; retrack = Game.Random.Float( 0.1f, 0.3f ) * Math.Clamp( flat / 10, 0.3f, 1 );
		var meet = Coordinator?.Intercept( enemy, WorldPosition, going.Length / Metre, Melee( "PredictionTimeLimit", 1 ) ) ?? enemy.WorldPosition;
		var back = (WorldPosition - meet).WithZ( 0 ); if ( back.Length > 0.3f * Metre ) meet += back.Normal * 0.25f * Metre;
		if ( Snap( meet ) is { } p && InSight( enemy ) && Route( p ) is not null ) { tracked = p; lostTrack = 0; return; }
		if ( Snap( enemy.WorldPosition ) is { } q ) { tracked = q; lostTrack = 0; }
	}

	/// <summary>A place put on the map, if the map is near enough to it (MaximumXZNavmeshSnapDistance, MaximumYNavmeshSnapDistance). Without a map: the place.</summary>
	Vector3? Snap( Vector3 at )
	{
		var nav = Scene.NavMesh; if ( !nav.IsEnabled ) return at;
		if ( nav.GetClosestPoint( at, Melee( "MaximumXZNavmeshSnapDistance", 2 ) * Metre ) is not { } p || MathF.Abs( p.z - at.z ) > MathF.Max( Melee( "MaximumYNavmeshSnapDistance", 2 ) * Metre, Coarse ) ) return null; return p;
	}
}
