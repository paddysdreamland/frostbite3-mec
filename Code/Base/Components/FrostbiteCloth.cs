using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Sandbox;
using SysMatrix = System.Numerics.Matrix4x4;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.Base;

/// <summary>One mesh of a cloth model as it was built; First is its first vertex's place among the cloth's.</summary>
sealed record ClothPart( string Name, Material Material, MeshSetModelLoader.Vertex[] Vertices, int[] Indices, int First );

/// <summary>What a mount model made from a ClothObjectBlueprint needs to move.</summary>
sealed class ClothModel
{
	public ClothData Data;
	public ClothPart[] Parts;
	public string Mesh;
	public List<ModelSlot> Slots;
	public GameMount Host;

	Model skinned;

	/// <summary>
	/// The same model with a bone for every triangle of the cloth, shared by all pieces of a kind. Bones are the way to move a
	/// model made in code: since Borealis the renderer copies its vertices once, and never looks at them again.
	/// </summary>
	public Model Skinned()
	{
		if ( skinned is not null ) return skinned;
		var builder = Model.Builder.WithName( Mesh + "_cloth" ); const float metre = MeshSetModelLoader.MetresToUnits;
		for ( int b = 0; b < Data.BoneCentres.Length; b++ ) builder.AddBone( $"cloth_{b}", MeshSetModelLoader.ToSbox( Data.BoneCentres[b] ) * metre, Rotation.Identity, null );
		Span<int> bones = stackalloc int[4]; Span<float> weights = stackalloc float[4];
		foreach ( var part in Parts )
		{
			var skin = new (Color32, Color32)[part.Vertices.Length];
			for ( int v = 0; v < skin.Length; v++ ) { Data.Skin( part.First + v, bones, weights ); skin[v] = MeshSetModelLoader.Weigh( bones, weights ); }
			MeshSetModelLoader.AddMesh( builder, part.Name, part.Material, part.Vertices, part.Indices, skin, null, 0, Room );
		}
		// the same slots in the same order, so a variation's materials and the checkers work as they do on the still one
		return skinned = Variations.Remember( builder.Create(), Mesh, Slots );
	}

	/// <summary>How far it may swing out of its shape at rest, units: half its size.</summary>
	float Room { get { var box = BBox.FromPoints( Data.Points.Select( p => MeshSetModelLoader.ToSbox( p ) * MeshSetModelLoader.MetresToUnits ) ); return MathF.Min( box.Size.Length * 0.5f, 20 * MeshSetModelLoader.MetresToUnits ); } }

	// alive as long as the model is
	static readonly ConditionalWeakTable<Model, ClothModel> known = new();
	public static void Remember( Model model, ClothModel cloth ) => known.AddOrUpdate( model, cloth );
	public static ClothModel Of( Model model ) => model is not null && known.TryGetValue( model, out var cloth ) ? cloth : null;
}

/// <summary>
/// Catalyst's flags, tarps and ribbons in the wind. A piece hangs still, as an ordinary model that all its like share, until
/// the camera is within the distance the game gives it; then a model with bones takes its place, which <see cref="ClothSimulation"/>
/// moves, until the camera is further off again. Everybody sees their own, nothing goes over the network. The level hands in the
/// pieces it places; spawned props are found here.
/// </summary>
[Alias( "Catalyst.CatalystCloth", "Frostbite3.MirrorsEdgeCatalyst.CatalystCloth" )]
public sealed class FrostbiteCloth : GameObjectSystem<FrostbiteCloth>
{
	/// <summary>Let flags, tarps and ribbons move.</summary>
	public static bool Enabled { get; set; } = true;
	/// <summary>
	/// The city's wind on cloth, in shares of the strength the game's environment gives (4 m/s). Four times is what looks like
	/// Catalyst to somebody who knows it (user, 2026-12-16), so the engine makes more of the number than this solver does.
	/// Fans and vents are not in it: theirs is strong enough as it stands.
	/// </summary>
	public static float WindShare { get; set; } = 4;

	const float Metre = MeshSetModelLoader.MetresToUnits;
	/// <summary>How many pieces may begin to move in one frame.</summary>
	const int Beginners = 4;

	sealed class Piece
	{
		public ModelRenderer Renderer;
		public ClothModel Cloth;
		public ClothSimulation Simulation;
		public SkinnedModelRenderer Moving;        // in its place while it moves
		public Transform Last;
		public LocalWind[] Fans; public int FansOf = -1;     // those that reach it, out of which lot
		// this step's, for the worker
		public SysVec3 Gravity; public ClothAir Air; public SysMatrix? Moved; public float Share;
	}

	readonly List<Piece> pieces = new();
	readonly HashSet<ModelRenderer> held = new();
	readonly List<Piece> stepping = new();
	Task work = Task.CompletedTask;
	ClothWind wind;
	float pending, nextSearch;
	readonly Dictionary<string, List<LocalWind>> fans = new();
	int lot;                                       // counts changes to the fans

	public int Count => pieces.Count;
	public int Moving => pieces.Count( p => p.Simulation is not null );

	public FrostbiteCloth( Scene scene ) : base( scene )
	{
		Listen( Stage.StartUpdate, 10, Tick, "Catalyst.Cloth" );
	}

	/// <summary>The fans and vents of a part of the city: Frostbite space. None to take them away.</summary>
	public void SetFans( string part, List<LocalWind> found )
	{
		if ( found is null || found.Count == 0 ) { if ( fans.Remove( part ) ) lot++; return; }
		fans[part] = found; lot++;
	}

	/// <summary>Let a renderer's cloth move when somebody is near; nothing for any other model.</summary>
	public void Add( ModelRenderer renderer )
	{
		if ( ClothModel.Of( renderer.Model ) is { } cloth && held.Add( renderer ) ) pieces.Add( new Piece { Renderer = renderer, Cloth = cloth } );
	}

	void Tick()
	{
		if ( Scene.IsEditor ) return;
		if ( Time.Now > nextSearch || Time.Now < nextSearch - 2 )
		{
			nextSearch = Time.Now + 1;
			foreach ( var prop in Scene.GetAllComponents<Prop>() ) if ( ClothModel.Of( prop.Model ) is not null && prop.GetComponent<ModelRenderer>() is { } r && !held.Contains( r ) ) Add( r );
		}
		if ( pieces.Count == 0 ) return;
		pending += Time.Delta;
		if ( !work.IsCompleted ) return;             // the last step is still being worked on: take both times together
		if ( work.IsFaulted ) { Log.Warning( $"Catalyst: cloth: {work.Exception?.InnerException?.Message}" ); Enabled = false; }

		foreach ( var p in stepping ) Show( p );
		stepping.Clear();

		if ( Scene.Camera is not { } camera ) return;
		var eye = camera.WorldPosition; var ahead = camera.WorldRotation.Forward; int begun = 0;
		for ( int i = pieces.Count - 1; i >= 0; i-- )
		{
			var p = pieces[i];
			if ( !p.Renderer.IsValid() ) { held.Remove( p.Renderer ); pieces.RemoveAt( i ); continue; }
			var box = p.Renderer.Model.Bounds.Transform( p.Renderer.WorldTransform ); float off = box.ClosestPoint( eye ).Distance( eye ) / Metre, reach = p.Cloth.Data.ActivationRadius;
			if ( !Enabled || off > reach + (p.Simulation is null ? 0 : 2) || !p.Renderer.GameObject.Active || p.Simulation is null && !p.Renderer.Enabled ) { if ( p.Simulation is not null ) End( p ); continue; }
			if ( p.Simulation is null ) { if ( begun++ >= Beginners ) continue; Begin( p ); }
			// what is behind the camera waits
			var to = box.Center - eye;
			if ( Vector3.Dot( to, ahead ) < -box.Size.Length ) continue;
			Prepare( p, off );
			stepping.Add( p );
		}
		float passed = MathF.Min( pending, 0.1f ); pending = 0;
		if ( stepping.Count == 0 ) return;
		var now = stepping.ToArray();
		work = Background.Run( () => { foreach ( var p in now ) Step( p, passed ); } );
	}

	static SysVec3 ToFrostbite( Vector3 v ) => new( v.y, v.z, v.x );

	void Prepare( Piece p, float off )
	{
		var world = p.Renderer.WorldTransform; float scale = MathF.Max( world.UniformScale, 0.001f );
		// rows: where Frostbite's world axes point in the piece's own space
		SysVec3 Local( Vector3 direction ) => ToFrostbite( world.Rotation.Inverse * direction ) / scale;
		SysVec3 x = Local( MeshSetModelLoader.ToSbox( SysVec3.UnitX ) ), y = Local( MeshSetModelLoader.ToSbox( SysVec3.UnitY ) ), z = Local( MeshSetModelLoader.ToSbox( SysVec3.UnitZ ) );
		var toLocal = new SysMatrix( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1 );
		p.Gravity = SysVec3.TransformNormal( p.Cloth.Data.Gravity, toLocal );
		p.Air = wind.At( Time.Now, ToFrostbite( world.Position ) / Metre, p.Cloth.Data.WindScale * WindShare, toLocal );
		if ( p.FansOf != lot || world != p.Last )
		{
			var box = p.Renderer.Model.Bounds.Transform( world ); var middle = ToFrostbite( box.Center ) / Metre; float half = box.Size.Length / 2 / Metre;
			p.FansOf = lot; p.Fans = fans.Values.SelectMany( x => x ).Where( f => SysVec3.Distance( f.Position, middle ) < f.Reach + half ).ToArray();
		}
		p.Air.Time = Time.Now;
		if ( p.Fans.Length > 0 )
		{
			var place = ToFrostbite( world.PointToLocal( Vector3.Zero ) ) / Metre; var toPiece = toLocal; toPiece.Translation = place;
			p.Air.Near = p.Fans.Select( f => ClothAir.Felt( f, Time.Now, p.Cloth.Data.WindScale, toPiece, 1 / scale ) ).ToArray();
		}
		float fade = MathF.Max( p.Cloth.Data.ActivationRadius - p.Cloth.Data.BlendOutDistance, 0.01f );
		p.Share = Math.Clamp( (p.Cloth.Data.ActivationRadius - off) / fade, 0, 1 );
		p.Moved = null;
		if ( world != p.Last )
		{
			// carried about: what hangs free is, for now, where it was in the world
			SysVec3 From( Vector3 point ) => ToFrostbite( world.PointToLocal( p.Last.PointToWorld( point ) ) ) / Metre;
			var o = From( Vector3.Zero ); SysVec3 a = From( MeshSetModelLoader.ToSbox( SysVec3.UnitX ) * Metre ) - o, b = From( MeshSetModelLoader.ToSbox( SysVec3.UnitY ) * Metre ) - o, c = From( MeshSetModelLoader.ToSbox( SysVec3.UnitZ ) * Metre ) - o;
			p.Moved = new SysMatrix( a.X, a.Y, a.Z, 0, b.X, b.Y, b.Z, 0, c.X, c.Y, c.Z, 0, o.X, o.Y, o.Z, 1 );
			p.Last = world;
		}
	}

	/// <summary>On a worker thread: nobody else touches the piece's simulation until it is done.</summary>
	static void Step( Piece p, float seconds )
	{
		var s = p.Simulation;
		if ( p.Moved is { } moved ) { if ( moved.Translation.Length() > 2 ) s.Reset(); else s.Moved( moved ); }
		s.Advance( seconds, p.Gravity, p.Air );
		s.Pose( p.Share );
	}

	static void Show( Piece p )
	{
		if ( p.Simulation is not { } s || !p.Moving.IsValid() || p.Moving.SceneModel is not { } model || !model.IsValid() ) return;
		for ( int b = 0; b < s.Centres.Length; b++ )
		{
			var q = s.Turns[b];                        // the axes change places, as they do in ToSbox, and so do a rotation's
			model.SetBoneOverride( b, new Transform( MeshSetModelLoader.ToSbox( s.Centres[b] ) * Metre, new Rotation( q.Z, q.X, q.Y, q.W ) ) );
		}
	}

	void Begin( Piece p )
	{
		wind ??= ClothWind.Read( p.Cloth.Host.Frostbite, "levels/sp/sp_maincity/sp_maincity" );
		p.Simulation = new ClothSimulation( p.Cloth.Data ); p.Last = p.Renderer.WorldTransform;
		var go = new GameObject( p.Renderer.GameObject, true, "cloth" ) { NetworkMode = NetworkMode.Never };
		go.Flags |= GameObjectFlags.NotSaved;
		p.Moving = go.AddComponent<SkinnedModelRenderer>(); p.Moving.UseAnimGraph = false; p.Moving.Model = p.Cloth.Skinned();
		p.Moving.RenderType = p.Renderer.RenderType; p.Moving.Tint = p.Renderer.Tint;
		Dress( p.Renderer, p.Moving );
		p.Simulation.Pose( 1 ); Show( p );
		p.Renderer.Enabled = false;
	}

	static void End( Piece p )
	{
		p.Simulation = null;
		if ( p.Renderer.IsValid() ) { p.Renderer.Enabled = true; if ( p.Moving.IsValid() ) Dress( p.Moving, p.Renderer ); }
		if ( p.Moving.IsValid() ) p.Moving.GameObject.Destroy();
		p.Moving = null;
	}

	/// <summary>Hand over the materials put on by a variation, or in place of checkers.</summary>
	static void Dress( ModelRenderer from, ModelRenderer to )
	{
		int slots = from.Model.Materials.Length;
		for ( int i = 0; i < slots; i++ ) if ( from.Materials.HasOverride( i ) ) to.Materials.SetOverride( i, from.Materials.GetOverride( i ) );
	}
}
