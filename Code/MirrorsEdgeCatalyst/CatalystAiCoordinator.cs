using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>What one of Catalyst's enemies has sensed of somebody: when last, when it saw them last, since when, where, and how (1-2 seen, 3 told by its group).</summary>
internal sealed class Sensing { public GameObject Who; public float Sensed, Seen = -100, First; public Vector3 At; public int Visibility; public bool Forced; }

/// <summary>
/// What Catalyst's AI coordinator does for all of its enemies at once (ServerAICoordinator, PamServerAICombatCoordinator and ServerAIGroup, read in
/// the game's code on 2026-12-19; the facts are in C:\FrostbitePort\reference\ai_map): the tickets for who may attack, who stands up close to whom,
/// who runs and who walks, how fast whom they fight is moving and where he will be met, where to spread out to, and the groups that tell each other
/// what they sense. The rules and numbers are Catalyst's. That there is one per scene, that every player and every NPC fought has tickets of his own,
/// and who belongs to which group are ours: Catalyst has one Faith, and its levels put the groups down.
/// </summary>
[Alias( "Catalyst.CatalystAiCoordinator" )]
public sealed class CatalystAiCoordinator : GameObjectSystem<CatalystAiCoordinator>
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	public CatalystAiCoordinator( Scene scene ) : base( scene ) => Listen( Stage.FinishUpdate, 4, Update, "CatalystAiCoordinator" );

	AiCoordinator rules;
	/// <summary>PamAICoordinatorData and the rest, read once.</summary>
	internal AiCoordinator Rules => rules ??= Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) is CatalystMount { Frostbite: not null } host ? Scene.GetSystem<CatalystDodges>()?.Rules( host ) : null;

	void Update()
	{
		if ( !Networking.IsHost ) return; var fighting = Scene.GetAllComponents<CatalystEnemy>().Where( e => e.IsValid() && e.Thinks && e.Enemy.IsValid() ).ToList();
		Queues(); Track( fighting ); Close( fighting ); Paces( fighting ); Keep(); Kills();
	}

	// ---- an end of their own (Suicide: 0x142C94020, 0x142C93860) ----

	readonly List<CatalystEnemy> ending = new();
	/// <summary>Marks one for its end. In the coordinator's next frame the first of those marked is dealt a blow of all its health, one a frame, so that it dies as from any other.</summary>
	internal void Ends( CatalystEnemy who ) { if ( !ending.Contains( who ) ) ending.Add( who ); }
	void Kills() { ending.RemoveAll( e => !e.IsValid() || e.Health < 1 ); if ( ending.Count > 0 ) { var e = ending[0]; ending.RemoveAt( 0 ); e.Ends(); } }

	// ---- tickets (ServerAICoordinator 0x142C95DD0, queues 0x142C97B50) ----

	/// <summary>
	/// One in the queue for a ticket: who, its score (the nearer to whom it fights the higher; holding one is the highest there is), whether it has asked since
	/// the queue was last gone through, and when it last gave one back.
	/// </summary>
	sealed class Ask { public CatalystEnemy Who; public float Score, Released = -100; public bool Asked; }
	readonly Dictionary<(GameObject For, int Type), List<Ask>> queues = new();
	/// <summary>0 for attacking (MeleeAttackSettings), 1 for getting ready to (PrepareAttackSettings).</summary>
	internal const int Attack = 0, Prepare = 1;
	(int Most, float Cools) Of( int type ) => type == Prepare ? (Rules?.PrepareTickets ?? 300, Rules?.PrepareCooldown ?? 3) : (Rules?.MeleeTickets ?? 2, Rules?.MeleeCooldown ?? 3);

	/// <summary>
	/// Asks for a ticket, and true if it has it. Whoever asks for the first time joins the queue and is told no; after that the queue sorts it by how near
	/// it is, and of those in front as many as there are tickets get one, unless they gave one back less than the cooldown ago. Whoever stops asking
	/// leaves the queue, ticket and all: to keep one, it has to ask in every frame.
	/// </summary>
	internal bool Ticket( CatalystEnemy who, int type )
	{
		if ( !who.Enemy.IsValid() ) return false; var key = (who.Enemy, type);
		if ( !queues.TryGetValue( key, out var q ) ) queues[key] = q = new();
		var e = q.Find( a => a.Who == who ); if ( e is null ) { q.Add( new Ask { Who = who, Asked = true } ); return false; }
		var (most, cools) = Of( type ); if ( Time.Now - e.Released < cools && e.Score != float.MaxValue ) return false;
		e.Asked = true; if ( e.Score <= 0 || q.IndexOf( e ) >= most ) return false;
		e.Score = float.MaxValue; return true;
	}

	/// <summary>Whether it holds one.</summary>
	internal bool Holds( CatalystEnemy who, int type ) => who.Enemy.IsValid() && queues.TryGetValue( (who.Enemy, type), out var q ) && q.Any( a => a.Who == who && a.Score == float.MaxValue );

	/// <summary>
	/// Gives it back. The data does that on an attempt to strike, on a blow that has landed and on letting somebody be (the ticket selectors' event
	/// -934446987, wired to all three), and the melee manager when whom it fights is as good as beaten. That it then waits the cooldown is our reading.
	/// </summary>
	internal void Release( CatalystEnemy who, int type ) { foreach ( var (key, q) in queues ) if ( key.Type == type ) foreach ( var a in q ) if ( a.Who == who && a.Score == float.MaxValue ) { a.Score = 0; a.Released = Time.Now; } }

	void Queues()
	{
		foreach ( var (key, q) in queues.ToList() )
		{
			for ( int i = 0; i < q.Count; i++ )
			{
				var a = q[i]; if ( !a.Asked || !a.Who.IsValid() || a.Who.Enemy != key.For ) { q.RemoveAt( i-- ); continue; }
				if ( a.Score != float.MaxValue ) a.Score = key.For.IsValid() ? 1 / MathF.Max( (key.For.WorldPosition - a.Who.WorldPosition).LengthSquared / (Metre * Metre), 0.0001f ) : 1;
				a.Asked = false;
				// one that scores higher changes places with the first in front of it that scores lower
				if ( a.Score > 0 ) for ( int k = 0; k < i; k++ ) if ( q[k].Score < a.Score ) { (q[k], q[i]) = (q[i], q[k]); break; }
			}
			if ( q.Count == 0 ) queues.Remove( key );
		}
	}

	// ---- how whom they fight moves (the controllable tracker) ----

	sealed class Trail { public readonly List<(float T, Vector3 At)> Points = new(); public Vector3 Velocity; public float Turn; }
	readonly Dictionary<GameObject, Trail> trails = new();

	/// <summary>
	/// Its velocity measured over half a second (0x14392FC20), and how fast it turns, in radians a second. How the game takes the turn from the points is
	/// not known; here it is the turn between the first and the second half of that half second.
	/// </summary>
	internal (Vector3 Velocity, float Turn) Motion( GameObject who ) => who.IsValid() && trails.TryGetValue( who, out var t ) ? (t.Velocity, t.Turn) : default;

	void Track( List<CatalystEnemy> fighting )
	{
		float now = Time.Now;
		foreach ( var who in fighting.Select( e => e.Enemy ).Distinct() )
		{
			if ( !trails.TryGetValue( who, out var t ) ) trails[who] = t = new(); t.Points.Add( (now, who.WorldPosition) ); t.Points.RemoveAll( p => now - p.T > 0.55f );
			if ( t.Points.Count < 2 ) continue; var (t0, a) = t.Points[0]; var (t1, b) = t.Points[^1]; if ( t1 - t0 < 0.05f ) continue; t.Velocity = (b - a) / (t1 - t0);
			var (tm, m) = t.Points.MinBy( p => MathF.Abs( p.T - (t0 + t1) / 2 ) ); var v1 = (m - a).WithZ( 0 ); var v2 = (b - m).WithZ( 0 );
			t.Turn = v1.Length > 0.05f * Metre * (tm - t0) && v2.Length > 0.05f * Metre * (t1 - tm) ? Around( MathF.Atan2( v2.y, v2.x ) - MathF.Atan2( v1.y, v1.x ) ) / MathF.Max( (t1 - t0) / 2, 0.01f ) : 0;
		}
		foreach ( var gone in trails.Keys.Where( k => !k.IsValid() || fighting.All( e => e.Enemy != k ) ).ToList() ) trails.Remove( gone );
	}
	static float Around( float radians ) { radians %= MathF.Tau; return radians > MathF.PI ? radians - MathF.Tau : radians < -MathF.PI ? radians + MathF.Tau : radians; }

	/// <summary>
	/// Where to meet somebody who is moving (0x143936160): by default where he will be in 0.18 s. If he and the one going after him both go faster than
	/// 0.75 m/s: turning less than 15 degrees a second, the point where the two meet going straight (0x14392E150), at most PredictionTimeLimit ahead;
	/// turning faster, of eight points around the circle he is turning on the one the other can get to with him nearest to it (0x14392DAA0).
	/// </summary>
	internal Vector3 Intercept( GameObject who, Vector3 from, float ownSpeed, float limit )
	{
		var at = who.WorldPosition; var (v3, turn) = Motion( who ); var v = v3.WithZ( 0 ) / Metre; float vT = v.Length, lead = 0.18f; var point = at + v * lead * Metre;
		if ( vT <= 0.75f || ownSpeed <= 0.75f ) return point;
		var d = (at - from).WithZ( 0 ) / Metre; var h = v / vT;
		if ( MathF.Abs( turn ) <= 0.2618f )
		{
			float a = vT * vT - ownSpeed * ownSpeed, b = 2 * vT * Vector3.Dot( h, d ), c = d.LengthSquared, disc = b * b - 4 * a * c, t = 0;
			if ( disc >= 0 && MathF.Abs( a ) > 1e-4f ) { float r = MathF.Sqrt( disc ), t1 = (-b + r) / (2 * a), t2 = (-b - r) / (2 * a); t1 = t1 < 0 ? float.MaxValue : t1; t2 = t2 < 0 ? float.MaxValue : t2; t = MathF.Min( t1, t2 ); if ( t == float.MaxValue ) t = 0; }
			return at + v * (MathF.Min( t, limit ) + lead) * Metre;
		}
		// the circle he is on: its middle a turn's radius to the side he turns to
		float radius = vT / MathF.Abs( turn ), heading = MathF.Atan2( h.y, h.x ); var side = new Vector3( -h.y, h.x, 0 ) * MathF.Sign( turn ); var middle = at / Metre + side * radius; float start = MathF.Atan2( at.y / Metre - middle.y, at.x / Metre - middle.x );
		Vector3 best = point; float nearest = float.MaxValue;
		for ( int i = 0; i < 8; i++ )
		{
			float angle = start + MathF.Sign( turn ) * (i + 1) * MathF.PI / 4; var on = middle + new Vector3( MathF.Cos( angle ), MathF.Sin( angle ), 0 ) * radius; float takes = (on - at / Metre).WithZ( 0 ).Length / vT; if ( takes > limit ) continue;
			// where he is by the time it gets there, and whether that is past the point
			float arrives = (on - from / Metre).WithZ( 0 ).Length / ownSpeed, by = start + turn * arrives; var there = middle + new Vector3( MathF.Cos( by ), MathF.Sin( by ), 0 ) * radius;
			if ( Vector3.Dot( on - there, new Vector3( -MathF.Sin( by ), MathF.Cos( by ), 0 ) * MathF.Sign( turn ) ) < 0 ) continue; float off = (on - there).WithZ( 0 ).Length;
			if ( off < nearest ) { nearest = off; best = (on * Metre).WithZ( at.z ); }
		}
		return best;
	}

	// ---- who is close to whom (PamServerAICombatCoordinator 0x143937500) ----

	readonly HashSet<CatalystEnemy> close = new(), near = new();
	void Close( List<CatalystEnemy> fighting )
	{
		close.Clear(); near.Clear(); var r = Rules; if ( r is null ) return;
		foreach ( var e in fighting ) { var to = (e.Enemy.WorldPosition - e.WorldPosition) / Metre; float flat = to.WithZ( 0 ).Length, up = MathF.Abs( to.z ); if ( flat < r.CloseRange && up < r.CloseRangeY ) close.Add( e ); if ( flat < r.NearRange && up < r.NearRangeY ) near.Add( e ); }
	}
	/// <summary>IsInCloseQuarters: up close to whom it fights.</summary>
	internal bool Closes( CatalystEnemy who ) => close.Contains( who );
	/// <summary>IsAnotherAIInCloseQuarters: another one is, with the same one. Catalyst has one Faith to fight; here it is the same somebody.</summary>
	internal bool AnotherCloses( CatalystEnemy who ) => close.Any( e => e != who && e.Enemy == who.Enemy );
	/// <summary>Another one is near whom it fights (0x143932D40): then a gunman does not fire bursts at him from near by.</summary>
	internal bool AnotherNear( CatalystEnemy who ) => near.Any( e => e != who && e.Enemy == who.Enemy );

	// ---- who runs and who walks (CombatSpeedDistribution) ----

	readonly Dictionary<CatalystEnemy, string> paces = new();
	/// <summary>
	/// The nearest to whom they fight run, the next ones jog, the ones after that walk, as many of each as their group's CombatSpeedDistribution has.
	/// That it is counted from the nearest is the game's order; how it counts is our reading.
	/// </summary>
	internal string Pace( CatalystEnemy who ) => paces.GetValueOrDefault( who, "Run" );
	void Paces( List<CatalystEnemy> fighting )
	{
		paces.Clear();
		foreach ( var g in fighting.GroupBy( e => (e.Group, e.Enemy) ) )
		{
			var rule = g.Key.Group?.Rules ?? Rules?.Groups; if ( rule is null ) continue; int i = 0;
			foreach ( var e in g.OrderBy( e => e.WorldPosition.DistanceSquared( e.Enemy.WorldPosition ) ) ) { paces[e] = i < rule.Runners ? "Run" : i < rule.Runners + rule.Joggers ? "Jog" : "Walk"; i++; }
		}
	}

	// ---- turns (one AI every 0.2 s may take somebody new: 0x1439970D0) ----

	float lastTaken = -100;
	/// <summary>Whether it may take somebody new to fight now; if so, the next one has to wait a fifth of a second.</summary>
	internal bool MayTake() { if ( Time.Now - lastTaken < 0.2f ) return false; lastTaken = Time.Now; return true; }

	// ---- where to spread out to (0x143936430) ----

	/// <summary>
	/// A place on the ring around whom they fight (IdealRepositionRadius) to step to while another one strikes: around where he will be in half a second,
	/// starting from where it stands now and going round both ways, the first that is on the map and far enough from the others. How many it tries and in
	/// which steps is ours (the game: six, with a 10).
	/// </summary>
	internal Vector3? Spread( CatalystEnemy who, Func<Vector3, Vector3?> footing )
	{
		var r = Rules; if ( r is null || !who.Enemy.IsValid() ) return null; var (v, _) = Motion( who.Enemy ); var middle = who.Enemy.WorldPosition + v.WithZ( 0 ) * 0.5f;
		var from = (who.WorldPosition - middle).WithZ( 0 ); float bearing = from.Length < 1 ? who.WorldRotation.Yaw() + 180 : Rotation.LookAt( from ).Yaw(); var others = Scene.GetAllComponents<CatalystEnemy>().Where( e => e != who && e.Enemy == who.Enemy ).ToList();
		foreach ( int step in new[] { 0, 1, -1, 2, -2, 3 } )
		{
			var there = middle + Rotation.FromYaw( bearing + step * 30 ).Forward * r.Ring * Metre; if ( footing( there ) is not { } ground ) continue;
			if ( others.Any( e => e.WorldPosition.Distance( ground ) < r.Apart * Metre || e.SpreadingTo is { } s && s.Distance( ground ) < r.Apart * Metre ) ) continue;
			return ground;
		}
		return null;
	}

	// ---- groups (ServerAIGroup) ----

	/// <summary>Who belongs together, what they have told each other, and who of them has fallen.</summary>
	internal sealed class Group { public readonly List<CatalystEnemy> Members = new(); public readonly List<string[]> Fallen = new(); public readonly List<Sensing> Shared = new(); public AiCoordinator.Group Rules; }
	readonly List<Group> groups = new();

	/// <summary>
	/// The group it belongs to. In Catalyst the level says that; here whoever comes into the world joins the group of the nearest one of them within thirty
	/// metres who is alive, or begins one of its own (ours).
	/// </summary>
	internal Group Join( CatalystEnemy who )
	{
		var near1 = Scene.GetAllComponents<CatalystEnemy>().Where( e => e != who && e.Group is not null && e.Health >= 1 && e.WorldPosition.Distance( who.WorldPosition ) < 30 * Metre ).MinBy( e => e.WorldPosition.DistanceSquared( who.WorldPosition ) );
		var g = near1?.Group; if ( g is null ) { g = new Group { Rules = Rules?.Groups ?? new() }; groups.Add( g ); }
		g.Members.Add( who ); return g;
	}

	/// <summary>
	/// It has left the group: dead, or gone. If it was killed and the group is to know (AlertGroupOnMemberKilled), all of them are told at once where
	/// whoever did it is, as if one of them had sensed it (0x142C93D10: the player, at his position, forced past DelaySharedSensingTime). Who did it is
	/// ours to say: whoever killed it, if he may be fought.
	/// </summary>
	internal void Leaves( CatalystEnemy who, bool killed, GameObject by )
	{
		var g = who.Group; if ( g is null ) return; g.Members.Remove( who ); if ( killed && who.Kinds is { } kinds ) g.Fallen.Add( kinds );
		if ( killed && g.Rules.AlertedByDeath && by.IsValid() && g.Members.Count > 0 ) Share( g, new Sensing { Who = by.Root, Sensed = Time.Now, First = Time.Now, At = by.Root.WorldPosition, Visibility = 3 }, true );
		if ( g.Members.Count == 0 ) groups.Remove( g );
	}

	/// <summary>
	/// One of them hands on what it senses (0x142C93160): only in a group that shares, and only once it has sensed it for DelaySharedSensingTime, unless it is
	/// forced; something the group knows already is updated if this is newer. What is told counts as told, not as seen (visibility 3).
	/// </summary>
	internal void Share( Group g, Sensing s, bool forced = false )
	{
		if ( g is null || !g.Rules.Shares || !s.Who.IsValid() ) return; if ( !forced && Time.Now - s.First < g.Rules.Delay ) return;
		var known = g.Shared.Find( x => x.Who == s.Who ); if ( known is null ) g.Shared.Add( new Sensing { Who = s.Who, Sensed = s.Sensed, First = s.First, At = s.At, Visibility = 3, Forced = forced } );
		else if ( s.Sensed > known.Sensed ) { known.Sensed = s.Sensed; known.At = s.At; }
	}

	/// <summary>What a group has been told is forgotten once nobody has sensed it for KeepSensingTime (one second at least; for ever if it is below 0) or he is gone (0x142C979E0).</summary>
	void Keep()
	{
		foreach ( var g in groups ) { float keep = g.Rules.Keep; g.Shared.RemoveAll( s => !s.Who.IsValid() || !CatalystEnemy.Alive( s.Who ) || keep >= 0 && Time.Now - s.Sensed > MathF.Max( keep, 1 ) ); }
		groups.RemoveAll( g => g.Members.All( m => !m.IsValid() ) );
	}

	/// <summary>IsMoreThanXPercentOfTypeDead: of those of a type in its group, so many in a hundred have fallen.</summary>
	internal float DeadOfType( CatalystEnemy who, string type )
	{
		var g = who.Group; if ( g is null ) return 0; int dead = g.Fallen.Count( k => AiBrain.Is( k, type ) ), alive = g.Members.Count( m => m.IsValid() && m.Is( type ) ); return dead + alive == 0 ? 0 : 100f * dead / (dead + alive);
	}
}
