using System;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;
using Sandbox.Npcs;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// One of Catalyst's enemies as an s&amp;box NPC. Health, factions, finding a way and dying are s&amp;box's (<see cref="BaseNpc"/>); what it notices, how
/// far it goes after somebody and what it does when is Catalyst's own decision tree with its numbers (<see cref="AiBrain"/>). What
/// each thing to do looks like in detail is the game's code and written anew here, after the numbers and the names of the animations.
/// </summary>
[Title( "Catalyst Enemy" ), Category( "Catalyst" ), Icon( "sports_martial_arts" )]
[Alias( "Catalyst.CatalystEnemy" )]
public sealed partial class CatalystEnemy : BaseNpc
{
	/// <summary>Catalyst's spawn template, which says who it is.</summary>
	[Property] public string Template { get; set; }
	public override string Faction => Factions.Enemy;
	protected override void OnStart()
	{
		// It goes on its own legs (CatalystEnemy.Legs). Those of s&amp;box's go, if an older copy still has them, and nobody can take hold of it.
		foreach ( var way in GetComponents<Sandbox.Npcs.Layers.MovementLayer>( true ).ToList() ) way.Destroy(); foreach ( var agent in GetComponents<NavMeshAgent>( true ).ToList() ) agent.Destroy(); Tags.Add( "physgun_disabled" );
		base.OnStart(); Dress(); Appears();
	}

	/// <summary>Its parts in the colours this one wears; materials cannot be saved with it, so everybody sees to that themselves.</summary>
	void Dress()
	{
		if ( Application.IsHeadless || Directory.Get( CatalystMount.MountIdent ) is not CatalystMount { Frostbite: not null } host || EnemyKind.Read( host.Frostbite, Template ) is not { } k || !Renderer.IsValid() ) return;
		foreach ( var part in Renderer.GameObject.Parent.Children )
			if ( part.Name.StartsWith( "body" ) && (part.Name.Length == 4 ? 0 : int.TryParse( part.Name[4..], out int n ) ? n : -1) is >= 0 and var i && i < k.Liveries.Count && k.Liveries[i] != 0 && part.GetComponent<ModelRenderer>() is { } r ) Variations.Apply( host, r, k.Liveries[i] );
	}

	bool appeared; RealTimeSince born = 0;
	/// <summary>
	/// Its own materials as soon as their shaders are ready, looked at every frame for its first three seconds rather than at the city's next round
	/// (usually there before anybody spawns one: FrostbiteShaders.Warm). Seen all the while, in the checker where a shader is still being made (user's call
	/// 2026-12-19: nothing hidden; it was kept out of sight for up to three seconds before).
	/// </summary>
	void Appears()
	{
		if ( appeared || Application.IsHeadless || !Renderer.IsValid() ) return; var host = Directory.Get( CatalystMount.MountIdent ) as CatalystMount; bool all = true;
		foreach ( var r in Renderer.GameObject.Parent.GetComponentsInChildren<ModelRenderer>() ) all &= LiftedMaterials.Settle( host, r ); appeared = all || born > 3;
	}

	/// <summary>What it is doing, by the name its authors gave it.</summary>
	[Property, ReadOnly] public string Doing => doing is null ? "" : $"{doing.Kind}: {doing.Name}";

	const float Metre = MeshSetModelLoader.MetresToUnits;
	EnemyKind kind; Dictionary<string, MotionClip> clips; string family, arms; Task loading; CatalystMount mount;

	async Task Load()
	{
		mount = Directory.Get( CatalystMount.MountIdent ) as CatalystMount; if ( mount?.Frostbite is null ) return;
		var k = await Task.RunInThreadAsync( () => EnemyKind.Read( mount.Frostbite, Template ) ); if ( k?.Brain is null ) { Log.Warning( $"Catalyst: {Template} has no mind" ); return; }
		family = EnemyClips.Family( k.Type ); arms = EnemyClips.Arms( k.Type ); clips = await Task.RunInThreadAsync( () => { _ = mount.VoiceRules; return EnemyClips.Of( mount, family ); } );
		lock ( EnemyClips.States ) foreach ( var (state, value) in k.States ) if ( EnemyClips.States.TryGetValue( state, out var name ) ) costs[name] = value;
		kind = k; look = Game.Random.Float( 0.02f ); if ( k.Gun is not null ) Scene?.GetSystem<CatalystDodges>()?.Rules( mount );
	}

	/// <summary>Whoever hurts it has its attention, and whoever killed it is what its group is told of (ours: as if it had seen him).</summary>
	protected override void OnDamaged( IDamageable.DamageEvent e )
	{
		if ( !bumped ) Struck( e );
		if ( e.Instigator.IsValid() && e.Instigator.Root is { } who && who != GameObject ) hurtBy = who;
		if ( kind is not null && e.Instigator.IsValid() && e.Instigator.Root is { } by && by != GameObject && GetDisposition( by ) != Disposition.Friendly ) { Meet( by ); wanted.Add( Papers( by ) ); }
	}
	GameObject hurtBy;

	float Flat => enemy is null ? float.MaxValue : (enemy.WorldPosition - WorldPosition).WithZ( 0 ).Length / Metre;
	float Above => enemy is null ? 0 : (enemy.WorldPosition.z - WorldPosition.z) / Metre;

	// ---- ground under its feet ----

	TimeUntil feel, checksActive; bool lost, strays, barelyMoved, everFought; Vector3? back, snapped; float snappedAt; Vector3 feltAt; TimeSince inactive;

	/// <summary>
	/// Whether it stands where the game's people can go. The game's pathfinder looks three metres about for somewhere to get back on (MaxSampleDistance).
	/// Farther off than that it can do nothing but stand there and look at whom it would fight, and those with a gun shoot. So it is in Catalyst (the user, 2026-12-17).
	/// </summary>
	void Feel()
	{
		Active();
		if ( !feel ) return; feel = 0.3f;
		// barely moved since the last look (FindNavmesh's own check: under 0.32 m; over how long the game measures it is not known, ours: these 0.3 s)
		barelyMoved = WorldPosition.Distance( feltAt ) < 0.32f * Metre; feltAt = WorldPosition;
		// Only where that can be told: the map is made as it goes, and some other game's level may have none.
		var nav = Scene.NavMesh; var city = Scene.GetSystem<CatalystNavigation>(); if ( !nav.IsEnabled || city is { Areas: > 0 } && !city.Knows( WorldPosition ) ) { lost = strays = false; back = null; (snapped, snappedAt) = (WorldPosition, Time.Now); return; }
		back = nav.GetClosestPoint( WorldPosition, 3 * Metre ); strays = back is not { } to || !OnMap( to ) && to.Distance( WorldPosition ) > 0.9f * Metre; lost = strays && (back is not { } near || !Unbarred( WorldPosition, near ));
		// Where its way could last begin on the map, and when: the game snaps the start of a way onto the map if that is within 0.6 m across and keeps the point
		// and the time (0x14392CFA0, 0.36 = 0.6 squared); FindNavmesh's three and thirty seconds are counted from then.
		if ( back is { } on && on.WithZ( 0 ).Distance( WorldPosition.WithZ( 0 ) ) <= 0.6f * Metre ) (snapped, snappedAt) = (on, Time.Now);
	}

	/// <summary>
	/// Whether it is doing anything, looked at every ten to eleven seconds (0x1439A9940 / 0x1439A3F10): one that has never had anybody to fight is, and one
	/// whom it fights can be reached by a way; one that has had somebody, and now has nobody or cannot get to him, is not. Only a group with DieOfInactivity
	/// lets that end it (the Suicide state).
	/// </summary>
	void Active()
	{
		everFought |= enemy is not null; if ( !checksActive ) return; checksActive = 10 + Game.Random.Float( 1 );
		if ( !everFought || enemy is not null && Reachable() ) inactive = 0;
	}

	/// <summary>
	/// Whether a player has the place in front of him: on his side of a line through him across the way he looks, or right where he is (0x14399F930, the
	/// game's one player; here any of them). Nobody is put back on the map where a player could see it happen.
	/// </summary>
	bool Watched( Vector3 at )
	{
		foreach ( var p in Scene.GetAllComponents<PlayerController>() )
		{
			if ( !p.IsValid() ) continue; var to = (at - p.WorldPosition).WithZ( 0 ); if ( to.Length < 0.01f * Metre ) return true;
			if ( Vector3.Dot( to, p.EyeAngles.ToRotation().Forward.WithZ( 0 ) ) > 0 ) return true;
		}
		return false;
	}

	/// <summary>s&amp;box lets things fall more than twice as hard as the real world does. What counts is how deep somebody fell: that fast it is after as many metres as in Catalyst.</summary>
	float Heavier => MathF.Sqrt( MathF.Max( Scene.PhysicsWorld.Gravity.Length, 1 ) / (9.81f * Metre) );

	protected override void Think()
	{
		if ( kind is null ) { loading ??= Load(); return; }
		if ( Group is null && Coordinator is { } c ) Group = c.Join( this );
		// going over a vault or a ledge: the clips have the body until it is over (CatalystEnemy.Links); a blow or a fall ends that
		if ( crossing is not null ) { if ( clipMoves || air ) crossing = null; else { Perceive(); Glance(); ChargeTick(); Crosses(); return; } }
		if ( !Grounded() ) return;
		Perceive(); Follows(); Idles(); Feel(); Glance(); Land(); ChargeTick(); if ( tipping ) return;       // down before its tip over an edge is over (CatalystEnemy.Falls)
		Trigger();
		if ( clipMoves ) { Carry(); return; }       // in the middle of something that takes its whole body: the brain waits for it (as the game's waits for ANT)
		if ( Surprised() ) return;
		facesEnemy = enemy is not null; rush = false;
		Brain();
		if ( !clipMoves ) Walk(); Strides();
	}

	// ---- what it does ----

	Vector3? goal; TimeUntil nextPath; bool facesEnemy;
	/// <summary>Where it means to step to while another one strikes, for the others to keep away from (MinimumRepositionEntitySeparation).</summary>
	internal Vector3? SpreadingTo { get; private set; }
}
