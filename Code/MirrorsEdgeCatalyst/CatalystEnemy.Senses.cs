using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Npcs;

namespace Frostbite3.MirrorsEdgeCatalyst;

// What it notices, what it remembers of whom, what its group tells it, and whom it fights: Catalyst's sensing manager and enemy manager
// (PamAISensingManager, PamServerEnemyManager), read in the game's code on 2026-12-19 (C:\FrostbitePort\reference\ai_map, section 3).
// Who may be fought at all is s&box's: players and whatever NPC its faction is hostile to. Catalyst knows only Faith.
public sealed partial class CatalystEnemy
{
	/// <summary>Whom it fights; null for nobody.</summary>
	internal GameObject Enemy => enemy;
	/// <summary>It has its mind and lives.</summary>
	internal bool Thinks => kind is not null && Health >= 1;
	/// <summary>Its group (CatalystAiCoordinator): who belongs together.</summary>
	internal CatalystAiCoordinator.Group Group;
	/// <summary>Whether it is of a type, or of a type that type is a kind of.</summary>
	internal bool Is( string type ) => AiBrain.Is( kind?.Kinds, type );
	internal string[] Kinds => kind?.Kinds;
	internal static bool Alive( GameObject who ) => who.IsValid() && (who.GetComponent<BaseNpc>() is not { } npc || npc.Health >= 1) && (HealthOf( who ) > 0);

	GameObject enemy; TimeSince noticed, sensed = 100; Vector3 seenAt; TimeUntil look; TimeSince told = 100;
	/// <summary>Whom it has sensed (the sensing manager's list).</summary>
	readonly List<Sensing> memory = new();
	/// <summary>Somebody it is to take on as soon as it is its turn.</summary>
	GameObject pending;
	/// <summary>The brain's readiness (AIReadiness): 1 idle, 2 alerted, 3 in a fight.</summary>
	int readiness = 1;
	/// <summary>For the debug view and the tests: 1 idle, 2 alerted, 3 in a fight.</summary>
	internal int Readiness => readiness;

	float S( string n, float d ) => kind.Sensing?[n] is { } v ? Convert.ToSingle( v ) : d;
	bool SensingFlag( string n ) => kind.Sensing?[n] is bool b && b;
	/// <summary>Where it sees from: 1.7 m over its feet, as the game has it when no head is given (0x143999F70).</summary>
	Vector3 Eye => WorldPosition + Vector3.Up * 1.7f * Metre;
	/// <summary>Where it looks for somebody: as high on them.</summary>
	static Vector3 EyeOf( GameObject who ) => who.WorldPosition + Vector3.Up * 1.7f * Metre;

	bool InSight( GameObject who )
	{
		var from = EyePosition; var to = CalculateEyePosition( who );
		var tr = Scene.Trace.Ray( from, to ).IgnoreGameObjectHierarchy( GameObject ).IgnoreGameObjectHierarchy( who.Root ).WithoutTags( "trigger", "npc", "ragdoll", CatalystLevel.Invisible ).Run();
		return !tr.Hit;
	}

	IEnumerable<GameObject> Others()
	{
		foreach ( var p in Scene.GetAllComponents<PlayerController>() ) yield return p.GameObject.Root;
		foreach ( var n in Scene.GetAllComponents<BaseNpc>() ) if ( n != this ) yield return n.GameObject;
	}

	/// <summary>Sandbox's "No Target" (npc_notarget): players are nobody to them, as with s&amp;box's own NPCs.</summary>
	static bool Spared( GameObject who ) => NpcConVars.NoTarget && who.IsValid() && who.GetComponentInChildren<PlayerController>().IsValid();

	/// <summary>Whether it may fight somebody at all: alive, to be hurt, and hostile by s&amp;box's factions (ours).</summary>
	bool Fightable( GameObject who ) => who.IsValid() && IsLiveTarget( who ) && !Spared( who ) && GetDisposition( who ) == Disposition.Hostile;

	/// <summary>
	/// Every fiftieth of a second (0x1439988E0): who is seen or felt, what is forgotten, what the group is told and tells, and whom to fight.
	/// </summary>
	void Perceive()
	{
		if ( enemy is not null && (!enemy.IsValid() || Spared( enemy )) ) SetEnemy( null );
		if ( !look ) return; look = 0.02f;
		if ( enemy is not null && !IsLiveTarget( enemy ) ) SetEnemy( null );
		if ( kind.Sensing?["SensingEnabled"] is false ) memory.Clear(); else Pass();
		Forgets(); Shares(); Chooses();
		// what the rest of it goes by: how long ago it saw them itself, and where they were last known to be
		if ( enemy is not null && memory.Find( m => m.Who == enemy ) is { } e ) { sensed = Time.Now - e.Seen; seenAt = e.At; if ( e.Visibility == 3 ) told = Time.Now - e.Sensed; }
		Notes();
	}

	/// <summary>
	/// One look round (0x143999F70). Whom it knows already it goes on sensing as long as they are within its sight's distance and nothing is in
	/// between, wherever it looks; somebody new it has to see within its cone, which looks where its eyes do: at the first it senses once there is one.
	/// Or it feels him near (the sixth sense). Within NeverLoseSensedCharacterRadius it does not lose anybody.
	/// </summary>
	void Pass()
	{
		float range = enemy is null ? kind.IdleRange : kind.CombatRange, far = S( "FovDistance", 25 ) * range, close = S( "FovCloseDistance", 10 ) * range;
		float wide = MathF.Cos( S( "FovAngle", 30 ) * 0.5f * MathF.PI / 180 ), wideClose = MathF.Cos( S( "FovCloseAngle", 120 ) * 0.5f * MathF.PI / 180 ), never = S( "NeverLoseSensedCharacterRadius", 0 );
		var eye = Eye; var first = memory.FirstOrDefault( m => m.Who.IsValid() ); var ahead = first is not null ? (EyeOf( first.Who ) - eye).Normal : WorldRotation.Forward; bool flat = SensingFlag( "CheckFovDistanceInXZOnly" );
		foreach ( var who in Others() )
		{
			var known = memory.Find( m => m.Who == who ); if ( known is null && !Fightable( who ) ) continue; if ( known is not null && !who.IsValid() ) continue;
			var to = EyeOf( who ) - eye; float d = (flat ? to.WithZ( 0 ) : to).Length / Metre; bool view = false;
			if ( d < far ) { if ( known is not null ) view = true; else if ( to.z / Metre <= S( "MaxAboveDist", 2 ) ) { float c = Vector3.Dot( ahead, to.Normal ); view = c >= wide || d <= close && c >= wideClose; } }
			bool felt = !view && Feels( who, to, range ), clear = (known is not null || view || felt) && InSight( who ), senses = clear && (view || felt);
			if ( known is not null )
			{
				if ( senses || to.Length / Metre < never ) { known.Sensed = Time.Now; known.At = who.WorldPosition; }
				if ( clear ) { known.Seen = Time.Now; known.Visibility = 1; }
			}
			else if ( senses ) memory.Add( new Sensing { Who = who, Sensed = Time.Now, Seen = Time.Now, First = Time.Now, At = who.WorldPosition, Visibility = 1 } );
		}
	}

	/// <summary>
	/// The sixth sense: somebody within a cylinder round it (SixSenseCylinderRadius, by the same range factor, and SixSenseCylinderHeight). Faith
	/// escapes it in the moves its kind lists as sneaky (SensingModifiers: a Protector's are crouching, sliding, hanging, jumping, coiling and
	/// standing still; a gunman has none), and by crouching if it says so (AvoidSixSenseByCrouching). Which move a player of s&amp;box is in is ours.
	/// </summary>
	bool Feels( GameObject who, Vector3 to, float range )
	{
		if ( to.WithZ( 0 ).Length / Metre >= S( "SixSenseCylinderRadius", 10 ) * range || MathF.Abs( to.z ) / Metre >= S( "SixSenseCylinderHeight", 3 ) ) return false;
		if ( who == enemy ) return true; int move = MoveOf( who ); if ( move < 0 ) return true;
		if ( move == Crouch && SensingFlag( "AvoidSixSenseByCrouching" ) ) return false;
		foreach ( var m in kind.Sensing?.List( "SensingModifiers" ).OfType<EbxObject>() ?? [] ) if ( m["Value"] is { } v && Convert.ToInt32( v ) == move && m.Get<bool>( "Sneaky" ) ) return false;
		return true;
	}

	/// <summary>Faith's moves by the game's numbers (MovementSystem.MoveEnum) that a player of s&amp;box can be told to be in.</summary>
	const int Walking = 1, Jumping = 2, Sliding = 6, StandingIdle = 15, Crouch = 19;
	/// <summary>Which of them a player is in: in the air, sliding (crouched and fast), crouched, standing still, or walking. Anybody else: none.</summary>
	static int MoveOf( GameObject who )
	{
		if ( who.GetComponentInChildren<PlayerController>() is not { } p || !p.IsValid() ) return -1; float flat = p.Velocity.WithZ( 0 ).Length;
		return !p.IsOnGround ? Jumping : p.IsDucking ? (flat > p.WalkSpeed * 1.2f ? Sliding : Crouch) : flat < 0.3f * Metre ? StandingIdle : Walking;
	}

	/// <summary>Who is gone or dead is forgotten, and so is whoever it has not sensed for DropSensedCharacterTime, unless he was put there by force (0x142CB5D90).</summary>
	void Forgets()
	{
		float drop = S( "DropSensedCharacterTime", 10 );
		memory.RemoveAll( m => !m.Who.IsValid() || !Alive( m.Who ) || !m.Forced && Time.Now - m.Sensed > drop );
	}

	/// <summary>What it senses itself goes to its group, and what the group knows comes to it: somebody new as told, somebody known if it is newer (0x142CB7690).</summary>
	void Shares()
	{
		if ( Group is null || Coordinator is not { } c ) return;
		foreach ( var m in memory ) if ( m.Visibility < 3 ) c.Share( Group, m );
		foreach ( var s in Group.Shared ) { var known = memory.Find( m => m.Who == s.Who ); if ( known is null ) memory.Add( new Sensing { Who = s.Who, Sensed = s.Sensed, First = s.First, At = s.At, Visibility = 3 } ); else if ( s.Sensed > known.Sensed ) { known.Sensed = s.Sensed; known.At = s.At; } }
	}

	/// <summary>
	/// Whom to fight (0x1439922F0): of those it senses whom it may fight, the one it fights already, else the nearest (which of several is ours: Catalyst
	/// has one). Nobody left: it lets go after UnsensedEnemyTimeout (0 for all of them). Somebody new: one of them every fifth of a second takes somebody
	/// new, the others wait their turn (0x1439970D0).
	/// </summary>
	void Chooses()
	{
		var best = memory.Where( m => m.Who.IsValid() && (m.Who == enemy || Fightable( m.Who )) ).OrderBy( m => m.Who == enemy ? 0 : 1 ).ThenBy( m => m.Who.WorldPosition.DistanceSquared( WorldPosition ) ).FirstOrDefault()?.Who;
		if ( best == enemy ) { pending = null; return; }
		if ( best is null ) { pending = null; if ( enemy is not null && memory.All( m => m.Who != enemy ) ) SetEnemy( null ); return; }
		if ( Coordinator?.MayTake() ?? true ) SetEnemy( best ); else pending = best;
	}

	/// <summary>
	/// Takes somebody on, or lets go (0x1439970D0). Taking on: it is in a fight now (readiness Combat), its melee manager begins anew, its gun waits a
	/// moment before the first shot. Letting go: idle again, the melee manager lets go, the tickets go back.
	/// </summary>
	void SetEnemy( GameObject who )
	{
		var was = enemy; if ( was == who ) return; pending = null;
		if ( who is null )
		{
			Uncharge(); enemy = null; readiness = 1; noticedAt = null; tracked = null; Disengage( false ); Coordinator?.Release( this, CatalystAiCoordinator.Attack ); Coordinator?.Release( this, CatalystAiCoordinator.Prepare ); Rethink();
			if ( was.IsValid() ) Loses( was ); return;
		}
		enemy = who; readiness = 3; noticed = told = 0; asks = 0; reached = 100; engagedSince = 0; attempted = 0; landed = 0; lettingBe = -1; aimsIn = Game.Random.Float( 0.5f, 1 ) / MathF.Max( (who.WorldPosition - WorldPosition).Length / Metre, 0.1f ); Rethink();
		var m = memory.Find( x => x.Who == who ); sensed = m is null ? 100 : Time.Now - m.Seen; seenAt = m?.At ?? who.WorldPosition; if ( m is not null && m.Visibility < 3 ) Spots();
	}

	/// <summary>Somebody is put before it, as if it had seen him: for whoever hurts it (whoever hurts it has its attention; ours), and for the test scenes.</summary>
	void Meet( GameObject who, bool seen = true )
	{
		if ( !who.IsValid() || Spared( who ) ) return; var m = memory.Find( x => x.Who == who );
		if ( m is null ) memory.Add( m = new Sensing { Who = who, First = Time.Now } ); m.Sensed = Time.Now; m.At = who.WorldPosition; if ( seen ) { m.Seen = Time.Now; m.Visibility = 1; } else m.Visibility = 3;
		if ( enemy != who && (enemy is null || seen) ) SetEnemy( who );
	}

	// ---- a place to go and look (Investigate) ----

	/// <summary>
	/// Where it has noticed something worth a look, and when (the brain's +0x210..+0x230). What sets that in the game is not known; here it is where it
	/// last saw whom it fights, the moment it loses sight of them (ours).
	/// </summary>
	Vector3? noticedAt; float noticedWhen; bool hadSight;
	void Notes()
	{
		bool sees = enemy is not null && sensed < 0.5f; if ( hadSight && !sees && enemy is not null ) { noticedAt = seenAt; noticedWhen = Time.Now; } hadSight = sees;
	}
}
