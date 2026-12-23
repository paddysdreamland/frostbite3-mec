using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Catalyst's bullets. They are things that fly, at 150 metres a second, with a trail behind them, and are heard passing by. Every machine
/// sees its own; what they do to somebody is done by the host alone.
/// </summary>
[Alias( "Catalyst.CatalystBullets" )]
public sealed class CatalystBullets : GameObjectSystem<CatalystBullets>
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	sealed class Bullet { public CatalystMount Host; public Gun Gun; public GameObject By, For; public Vector3 At, From, Way; public float Damage, Age; public bool Passed; public CatalystEffects.Playing Trail; }
	readonly List<Bullet> flying = new();

	public CatalystBullets( Scene scene ) : base( scene ) => Listen( Stage.FinishUpdate, 5, Update, "CatalystBullets" );

	/// <param name="damage">What it costs whom it is meant for; nothing for one that is not meant to hit, or on any machine but the host's.</param>
	/// <param name="meant">Whom it may hurt: one that is meant to miss goes past them.</param>
	internal void Fire( CatalystMount host, Gun gun, GameObject by, GameObject meant, Vector3 from, Vector3 way, float damage )
	{
		if ( gun is null || flying.Count > 200 ) return; var b = new Bullet { Host = host, Gun = gun, By = by, For = meant, At = from, From = from, Way = way.Normal, Damage = damage }; flying.Add( b );
		if ( gun.Trail is not null ) b.Trail = Scene.GetSystem<CatalystEffects>()?.Follow( host, gun.Trail, () => new Transform( b.At, Rotation.LookAt( b.Way ) ) );
	}

	void Update()
	{
		float dt = Time.Delta; if ( dt <= 0 ) return; var ear = Sound.Listener.Position;
		for ( int i = flying.Count - 1; i >= 0; i-- )
		{
			var b = flying[i]; var to = b.At + b.Way * (b.Gun.Speed * Metre * dt); b.Age += dt;
			var query = Scene.Trace.Ray( b.At, to ).WithoutTags( "trigger", "debris", "playerclip", CatalystLevel.Invisible ); if ( b.By.IsValid() ) query = query.IgnoreGameObjectHierarchy( b.By.Root ); var tr = query.Run(); var end = tr.Hit ? tr.EndPosition : to;
			if ( !b.Passed && b.Gun.FlyBy is not null ) Passes( b, b.At, end, ear ); b.At = end;
			if ( tr.Hit ) Lands( b, tr ); if ( tr.Hit || b.Age > b.Gun.Lives ) { b.Trail?.Stop(); flying.RemoveAt( i ); }
		}
	}

	/// <summary>It goes by somebody's ear, unless it has only just left the gun.</summary>
	void Passes( Bullet b, Vector3 from, Vector3 to, Vector3 ear )
	{
		var along = to - from; if ( along.IsNearZeroLength ) return; float share = Vector3.Dot( ear - from, along ) / along.LengthSquared; if ( share is < 0 or > 1 ) return;
		var near = from + along * share; if ( near.Distance( ear ) > b.Gun.FlyByWithin * Metre || near.Distance( b.From ) < 2 * Metre ) return;
		b.Passed = true; Scene.GetSystem<FrostbiteOneShots>()?.Play( b.Host, b.Gun.FlyBy, SoundGraph.Start, () => near );
	}

	void Lands( Bullet b, SceneTraceResult tr )
	{
		// nothing comes off people: the game has nothing down for that
		bool somebody = tr.GameObject.IsValid() && (tr.GameObject.Root.GetComponent<Sandbox.Npcs.BaseNpc>().IsValid() || tr.GameObject.Root.GetComponentInChildren<PlayerController>().IsValid() || tr.GameObject.Tags.Has( "ragdoll" ));
		if ( !somebody ) { int wall = SurfaceLoader.Material( tr.Surface ); Scene.GetSystem<CatalystEffects>()?.Meet( b.Host, b.Gun.Material, wall, tr.HitPosition, -tr.Normal ); Scene.GetSystem<CatalystHoles>()?.Put( b.Host, b.Gun.Material, wall, tr ); } if ( !tr.GameObject.IsValid() ) return;
		if ( tr.Body.IsValid() && Networking.IsHost ) tr.Body.ApplyImpulseAt( tr.HitPosition, b.Way * b.Gun.Push * Metre );
		if ( b.Damage <= 0 || !Networking.IsHost ) return; var who = tr.GameObject.Root;
		// they do not shoot each other
		if ( b.By.IsValid() && who.GetComponent<CatalystEnemy>().IsValid() && b.By.GetComponent<CatalystEnemy>().IsValid() ) return;
		if ( tr.GameObject.GetComponentInParent<Component.IDamageable>() is not { } body && who.GetComponentInChildren<Component.IDamageable>() is not { } body2 ) return;
		if ( who.GetComponentInChildren<PlayerController>().IsValid() ) { if ( !CatalystDodges.MayHurt( who ) ) return; if ( b.By.IsValid() ) b.By.GetComponent<CatalystEnemy>()?.ShotHeard( who ); }
		var info = new DamageInfo( b.Damage, b.By, null ) { Origin = b.From, Position = tr.HitPosition }; info.Tags.Add( "bullet" );
		(tr.GameObject.GetComponentInParent<Component.IDamageable>() ?? who.GetComponentInChildren<Component.IDamageable>()).OnDamage( info );
	}

	public override void Dispose() { foreach ( var b in flying ) b.Trail?.Stop(); flying.Clear(); base.Dispose(); }
}

/// <summary>
/// What players do that throws the aim of those who shoot at them (PamAICoordinatorData, AimingPenalties). Faith has a name for every move;
/// of s&amp;box's player it can be told when he jumps, slides and strikes.
/// </summary>
[Alias( "Catalyst.CatalystDodges" )]
public sealed class CatalystDodges : GameObjectSystem<CatalystDodges>
{
	sealed class Seen { public bool Ground = true, Ducks; public float Until; public readonly Dictionary<string, float> Last = new(); }
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<PlayerController, Seen> seen = new(); AiCoordinator rules;
	public CatalystDodges( Scene scene ) : base( scene ) => Listen( Stage.FinishFixedUpdate, 5, Update, "CatalystDodges" );

	internal AiCoordinator Rules( CatalystMount host ) => rules ??= AiCoordinator.Read( host.Frostbite );

	void Update()
	{
		if ( rules is null || !Networking.IsHost ) return;
		foreach ( var p in Scene.GetAllComponents<PlayerController>() )
		{
			var s = seen.GetValue( p, _ => new() ); bool ground = p.IsOnGround, ducks = p.IsDucking; var speed = p.Velocity; if ( s.Ground && !ground && speed.z > 80 ) Did( p, "Jump" ); if ( ducks && !s.Ducks && ground && speed.WithZ( 0 ).Length > p.WalkSpeed * 1.2f ) Did( p, "Slide" ); (s.Ground, s.Ducks) = (ground, ducks);
		}
	}

	internal void Did( PlayerController p, string move )
	{
		if ( rules is null || !p.IsValid() || !rules.Penalties.TryGetValue( move, out var penalty ) ) return; var s = seen.GetValue( p, _ => new() );
		if ( s.Last.TryGetValue( move, out float last ) && Time.Now - last < penalty.Every ) return; s.Last[move] = Time.Now; s.Until = MathF.Max( s.Until, Time.Now + penalty.For );
	}

	/// <summary>
	/// Whoever has just been hurt cannot be hurt again for a second, by a blow or a bullet, and a little longer if it has left them with next to
	/// nothing (Faith's InDamageGracePeriod and IsLastChance). True, and it begins anew, if it is over.
	/// </summary>
	internal static bool MayHurt( GameObject who )
	{
		string whom = who.Network.Owner is { } owner ? owner.SteamId.ToString() : who.Id.ToString(); if ( hurt.TryGetValue( whom, out var was ) && Time.Now - was.At >= 0 && Time.Now - was.At < was.For ) return false;
		hurt[whom] = (Time.Now, CatalystEnemy.HealthOf( who ) <= 30 ? 1.2f : 1); return true;
	}
	static readonly Dictionary<string, (float At, float For)> hurt = new();

	/// <summary>Whoever shoots at them just now misses.</summary>
	internal bool Evades( GameObject who ) => who.IsValid() && who.GetComponentInChildren<PlayerController>() is { } p && p.IsValid() && seen.TryGetValue( p, out var s ) && s.Until > Time.Now;
}
