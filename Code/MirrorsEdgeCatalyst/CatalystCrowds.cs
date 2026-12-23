using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The city's crowds: cars, drones, boats and people on Catalyst's own network, moved by <see cref="CrowdSimulation"/>. Every
/// player sees their own, as in the game, where crowds are client side: nothing here is sent over the network, and nothing
/// collides. People play the game's own animations, at the pace they really go.
/// </summary>
sealed class CatalystCrowds : IDisposable
{
	sealed class Body
	{
		public GameObject Object;
		public List<SkinnedModelRenderer> Skins;   // of people
		public CrowdClip Clip;
		public float Offset;                       // seconds into its animation, so that they don't march in step
		public int Lod;
	}

	sealed class Running
	{
		public CrowdFlow Flow;
		public BBox Extent;
		public int Seed;
		public CrowdSimulation Simulation;      // made when the camera first comes near
		public GameObject Root;
		public Body[] Members;
		public bool Loading, Shown;
		public int Visible;
	}

	readonly List<Running> flows = new();
	readonly GameObject root;
	readonly Func<string, Task<Model>> load;
	readonly Func<Guid, string, CrowdClip> clip;
	readonly float share;
	readonly Dictionary<string, Task<Model>> models = new( StringComparer.OrdinalIgnoreCase );
	bool disposed;

	public bool Vehicles = true, People = true;
	/// <summary>People further off than this are not there, metres.</summary>
	public float PeopleDistance = 200;
	/// <summary>How far into their animation people start, seconds (CrowdRenderComponentData.MaxAnimationOffset, 5 in every crowd).</summary>
	const float MaxAnimationOffset = 5;
	/// <summary>How many people may appear in one frame: each brings a skeleton, and whole squares come into range at once.</summary>
	const int NewPeople = 24;

	public string Status => $"{flows.Count( f => f.Shown )} of {flows.Count} flows running, {flows.Where( f => f.Flow.Vehicles ).Sum( f => f.Visible )} vehicles and {flows.Where( f => !f.Flow.Vehicles ).Sum( f => f.Visible )} people in sight";

	/// <summary>For the debug view (CatalystDebugView): every flow, its extent and its simulation if it runs.</summary>
	internal IEnumerable<(CrowdFlow Flow, BBox Extent, CrowdSimulation Simulation)> Flows => flows.Select( f => (f.Flow, f.Extent, f.Shown ? f.Simulation : null) );

	/// <summary>Everybody on the routes that run now, and the crowd each belongs to.</summary>
	public IEnumerable<(string Crowd, CrowdSimulation.Member Member)> Movers => flows.Where( f => f.Shown && f.Simulation is not null ).SelectMany( f => f.Simulation.Members.Select( m => (f.Flow.Crowd, m) ) );

	/// <summary>The route whose road passes nearest to a point: how many it has, how many of them are within 100 m, and how fast they get along.</summary>
	public string Nearest( Vector3 eye )
	{
		Running best = null; float near = float.MaxValue; var at = new System.Numerics.Vector3( eye.y, eye.z, eye.x ) / MeshSetModelLoader.MetresToUnits;
		foreach ( var f in flows )
		{
			if ( f.Simulation is null || !f.Shown ) continue;
			foreach ( var n in f.Flow.Nodes )
				foreach ( var (to, _) in n.Next )
				{
					var way = f.Flow.Nodes[to].Position - n.Position;
					float share = Math.Clamp( System.Numerics.Vector3.Dot( at - n.Position, way ) / MathF.Max( way.LengthSquared(), 0.01f ), 0, 1 ), d = System.Numerics.Vector3.Distance( at, n.Position + way * share );
					if ( d < near ) { near = d; best = f; }
				}
		}
		if ( best is null ) return "none";
		var members = best.Simulation.Members.Where( m => m.Present ).ToList(); int here = members.Count( m => System.Numerics.Vector3.Distance( m.Position, at ) < 100 );
		return $"{best.Flow.Crowd} #{best.Seed}, {near:0} m away: {members.Count} of {best.Flow.Members} on the whole route, {here} within 100 m of you; {(members.Count > 0 ? members.Average( m => m.Speed ) : 0):0.0} m/s, meant to go {best.Flow.Settings.Speed.X:0.#}-{best.Flow.Settings.Speed.Y:0.#}";
	}

	public CatalystCrowds( GameObject parent, IEnumerable<CrowdFlow> found, float share, Func<string, Task<Model>> load, Func<Guid, string, CrowdClip> clip )
	{
		this.load = load; this.share = share; this.clip = clip;
		root = new GameObject( parent, true, "crowds" ) { NetworkMode = NetworkMode.Never };
		root.Flags |= GameObjectFlags.NotSaved;
		int seed = 1;
		// flows that are switched off belong to missions and time of day, which drive them through the level's logic
		foreach ( var f in found.Where( f => f.Enabled && f.Looks.Count + f.FemaleLooks.Count > 0 && f.Members > 0 ) )
			flows.Add( new Running { Flow = f, Seed = seed++, Extent = BBox.FromPoints( new[] { Place( f.Min ), Place( f.Max ) } ) } );
	}

	static Vector3 Place( System.Numerics.Vector3 v ) => MeshSetModelLoader.ToSbox( v ) * MeshSetModelLoader.MetresToUnits;

	public void Update( Vector3 eye, float delta )
	{
		if ( disposed || !root.IsValid() ) return;
		int added = 0;
		foreach ( var f in flows )
		{
			bool people = !f.Flow.Vehicles;
			float cull = (people ? MathF.Min( f.Flow.CullDistance, PeopleDistance ) : f.Flow.CullDistance) * MeshSetModelLoader.MetresToUnits;
			if ( !(people ? People : Vehicles) || f.Extent.ClosestPoint( eye ).Distance( eye ) > cull )
			{
				// out of range: it stands still until the camera is back, as nobody can tell
				if ( f.Shown ) { f.Shown = false; f.Visible = 0; f.Root.Enabled = false; }
				continue;
			}
			if ( f.Members is null ) { if ( !f.Loading ) { f.Loading = true; _ = Make( f ); } continue; }
			if ( !f.Shown ) { f.Shown = true; f.Root.Enabled = true; }
			// the camera, in the game's space: people near it mind each other (AvoidanceSuppressDistance)
			f.Simulation.Step( MathF.Min( delta, 0.1f ), new System.Numerics.Vector3( eye.y, eye.z, eye.x ) / MeshSetModelLoader.MetresToUnits );
			bool flies = f.Flow.Settings.Behaviour is "Drones" or "Naive";   // these climb without tipping back (ours)
			f.Visible = 0;
			for ( int i = 0; i < f.Members.Length; i++ )
			{
				var m = f.Simulation.Members[i]; var body = f.Members[i]; var go = body.Object;
				var at = Place( m.Position ); float off = at.Distance( eye );
				bool show = m.Present && off < cull, appears = show && !go.Enabled;
				if ( appears && people && added++ >= NewPeople ) continue;
				if ( go.Enabled != show ) go.Enabled = show;
				if ( !show ) continue;
				f.Visible++;
				var way = MeshSetModelLoader.ToSbox( m.Heading );
				// (drones bob in their own movement, as the game moves them: CrowdSimulation; the wobble by eye from 2026-12-17 is gone)
				if ( flies && way.WithZ( 0 ).LengthSquared > 1e-4f ) way = way.WithZ( 0 );
				if ( people ) way = way.WithZ( 0 );         // upright on slopes
				go.WorldTransform = new Transform( at, Rotation.LookAt( way, Vector3.Up ), m.Scale );
				if ( people ) Animate( f, body, m, off / MeshSetModelLoader.MetresToUnits, appears );
			}
		}
	}

	static void Animate( Running f, Body body, CrowdSimulation.Member m, float metres, bool appears )
	{
		int lod = 0; while ( lod < f.Flow.LodDistances.Length && metres > f.Flow.LodDistances[lod] ) lod++;
		// feet stay where they tread: the walk is as fast as the walker
		float rate = body.Clip is { Speed: > 0 } walk ? m.Speed / walk.Speed : 1;
		foreach ( var r in body.Skins )
		{
			if ( !r.IsValid() || r.Model is null ) continue;
			if ( appears || body.Lod != lod ) r.LodOverride = lod;   // the engine stops at the last one a model has
			if ( MathF.Abs( r.PlaybackRate - rate ) > 0.02f ) r.PlaybackRate = rate;
			if ( appears && body.Clip is not null && r.SceneModel.IsValid() ) r.Sequence.Time = (body.Offset + Time.Now) % (body.Clip.Frames.Length / body.Clip.FrameRate);
		}
		body.Lod = lod;
	}

	async Task Make( Running f )
	{
		var simulation = new CrowdSimulation( f.Flow, f.Seed, share );
		// only the looks its members actually drew
		string Blueprint( CrowdSimulation.Member m, int slot ) => (m.Female ? f.Flow.FemaleLooks : f.Flow.Looks)[slot][m.Look[slot]].Blueprint;
		foreach ( var blueprint in simulation.Members.SelectMany( m => Enumerable.Range( 0, m.Look.Length ).Select( s => Blueprint( m, s ) ) ).Distinct().ToList() )
		{
			await Load( blueprint );
			if ( disposed || !root.IsValid() ) return;
		}
		CrowdClip men = null, women = null;
		if ( !f.Flow.Vehicles )
		{
			// the models are there, so the clips have been read
			men = clip( f.Flow.MaleClip.Controller, f.Flow.MaleClip.Skeleton ); women = clip( f.Flow.FemaleClip.Controller, f.Flow.FemaleClip.Skeleton );
		}
		f.Root = new GameObject( root, true, f.Flow.Crowd ) { NetworkMode = NetworkMode.Never };
		var members = new Body[simulation.Members.Length];
		for ( int i = 0; i < members.Length; i++ )
		{
			var m = simulation.Members[i]; var go = new GameObject( f.Root, false, "member" ) { NetworkMode = NetworkMode.Never };
			members[i] = new Body { Object = go, Clip = m.Female ? women : men, Offset = Game.Random.Float( MaxAnimationOffset ), Skins = new() };
			for ( int s = 0; s < m.Look.Length; s++ )
			{
				if ( Load( Blueprint( m, s ) ).Result is not { } model ) continue;
				var renderer = f.Flow.Vehicles ? go.AddComponent<ModelRenderer>() : go.AddComponent<SkinnedModelRenderer>();
				renderer.Model = model; LiftedMaterials.Settle( Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) as CatalystMount, renderer );
				// the models bring a soft shadow of their own, and Catalyst gives crowds no other (MaximumCascadeForFullShadows -1)
				renderer.RenderType = ModelRenderer.ShadowRenderType.Off;
				if ( renderer is not SkinnedModelRenderer skin ) continue;
				skin.UseAnimGraph = false;
				if ( members[i].Clip is { } plays ) skin.Sequence.Name = plays.Name;
				members[i].Skins.Add( skin );
			}
		}
		f.Simulation = simulation; f.Members = members;
	}

	Task<Model> Load( string blueprint ) => models.TryGetValue( blueprint, out var task ) ? task : models[blueprint] = load( blueprint );

	public void Dispose()
	{
		disposed = true;
		if ( root.IsValid() ) root.Destroy();
		flows.Clear(); models.Clear();
	}
}
