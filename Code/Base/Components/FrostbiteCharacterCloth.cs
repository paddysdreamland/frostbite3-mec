using System;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Sandbox;
using SysMatrix = System.Numerics.Matrix4x4;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.Base;

/// <summary>
/// A character's cloth (Rebecca's coat, Plastic's hair): the cloth model of its ClothObjectBlueprint, a bone for each triangle, moved by
/// <see cref="ClothSimulation"/> with its fixed points where the body has them now (<see cref="ClothAnchors"/>), its free part swinging
/// behind when the character walks or turns but held to the body by the cloth's own anchor maps and kept out of the body's capsules (both
/// read from the file, see ClothData), in the city's wind as the cloth's WindScale takes it, and the game's gravity for it. It lives in the
/// character's own space (a child of its root, as the body is) and is worked out before the frame is drawn, from the pose the body is drawn
/// in: one taken earlier left it a frame or two behind the body (user, 2026-12-18). Ours: simulated at any distance (the few lair
/// characters), on the main thread, the solver's own stiffness and steps (see ClothSimulation).
/// </summary>
[Alias( "Catalyst.CatalystCharacterCloth", "Frostbite3.MirrorsEdgeCatalyst.CatalystCharacterCloth" )]
public sealed class FrostbiteCharacterCloth : Component
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	internal ClothModel Cloth; internal SkinnedModelRenderer Body; internal Frostbite3.Formats.Skeleton Skeleton; internal GameMount Mount;
	internal (int[] Bones, float[] Weights)[] Binding;
	/// <summary>Drawn for shadows only (Faith's hair to her own eyes: a third-person part).</summary>
	internal bool ShadowOnly;

	SkinnedModelRenderer shown; ClothSimulation simulation; Transform last; bool started; static ClothWind wind;
	Transform[] rest, pose;                                 // the skeleton's bones at rest, and the body's now, in its own space
	Vector3[][] atBone, turnedBone;                         // each point's place and normal in each of its bones at rest
	(int Bone, Vector3 A, Vector3 B)[] capsulesAt;          // the body's capsules' ends in their bones at rest
	SysVec3[] anchors, normals, before; ClothSimulation.Capsule[] capsules;

	static SysVec3 ToFrostbite( Vector3 v ) => new( v.y, v.z, v.x );

	protected override void OnStart()
	{
		if ( Cloth is null || Skeleton is null ) { Enabled = false; return; }
		shown = AddComponent<SkinnedModelRenderer>(); shown.UseAnimGraph = false; shown.Model = Cloth.Skinned(); LiftedMaterials.Settle( Mount, shown );
		var d = Cloth.Data; simulation = new ClothSimulation( d ); anchors = d.Points.ToArray(); normals = d.Normals?.ToArray() ?? new SysVec3[anchors.Length];
		rest = Skeleton.Model.Select( m => FrostbiteLevel.ToTransform( m ).WithScale( 1 ) ).ToArray(); pose = new Transform[rest.Length];
		atBone = new Vector3[anchors.Length][]; turnedBone = new Vector3[anchors.Length][];
		for ( int i = 0; i < anchors.Length; i++ )
		{
			if ( Binding?[i] is not { Bones: not null, Weights: not null } bind || bind.Bones.Any( b => b < 0 || b >= rest.Length ) ) continue;
			var at = MeshSetModelLoader.ToSbox( d.Points[i] ) * Metre; var normal = MeshSetModelLoader.ToSbox( d.Normals?[i] ?? SysVec3.UnitY );
			atBone[i] = bind.Bones.Select( b => rest[b].PointToLocal( at ) ).ToArray(); turnedBone[i] = bind.Bones.Select( b => rest[b].Rotation.Inverse * normal ).ToArray();
		}
		capsulesAt = (d.Colliders ?? []).Where( c => c.Bone >= 0 && c.Bone < rest.Length )
			.Select( c => (c.Bone, rest[c.Bone].PointToLocal( MeshSetModelLoader.ToSbox( c.Centre - c.Axis * c.Half ) * Metre ), rest[c.Bone].PointToLocal( MeshSetModelLoader.ToSbox( c.Centre + c.Axis * c.Half ) * Metre )) ).ToArray();
		capsules = (d.Colliders ?? []).Where( c => c.Bone >= 0 && c.Bone < rest.Length ).Select( c => new ClothSimulation.Capsule { RadiusA = c.RadiusA, RadiusB = c.RadiusB } ).ToArray();
		wind ??= Mount?.Frostbite is { } fs ? ClothWind.Read( fs, "levels/sp/sp_maincity/sp_maincity" ) : null;
	}

	protected override void OnPreRender()
	{
		if ( simulation is null || !Body.IsValid() || Body.SceneModel is not { } body || !body.IsValid() ) return;
		float dt = Time.Delta;
		if ( dt <= 0 || !FrostbiteCloth.Enabled ) { Show(); return; }
		// the body's bones as it is drawn this frame, in its own space, which is the cloth's (both sit on the character's root as they are)
		var model = body.Transform;
		for ( int b = 0; b < pose.Length; b++ ) pose[b] = model.ToLocal( body.GetBoneWorldTransform( b ) );
		// every point where the body has it now, in the cloth's own (Frostbite, metres) space: the fixed ones are held there, the free ones are
		// held near it, and the whole cloth is put there to begin with and after a jump. In the rest pose instead, a coat could start half way
		// round the body (Rebecca sitting: her clip has the body turned) and wound itself up swinging back (user, 2026-12-18).
		before ??= anchors.ToArray(); Array.Copy( anchors, before, anchors.Length ); float jump = 0;
		for ( int i = 0; i < anchors.Length; i++ )
		{
			if ( atBone[i] is not { } at || Binding[i] is not { Bones: { } bones, Weights: { } weights } ) continue;
			var p = Vector3.Zero; var n = Vector3.Zero;
			for ( int k = 0; k < bones.Length; k++ ) { p += pose[bones[k]].PointToWorld( at[k] ) * weights[k]; n += pose[bones[k]].Rotation * turnedBone[i][k] * weights[k]; }
			anchors[i] = ToFrostbite( p ) / Metre; if ( n.LengthSquared > 1e-12f ) normals[i] = SysVec3.Normalize( ToFrostbite( n ) );
			if ( started ) jump = MathF.Max( jump, SysVec3.DistanceSquared( anchors[i], before[i] ) );
		}
		for ( int c = 0; c < capsulesAt.Length; c++ )
		{
			var (bone, a, b) = capsulesAt[c];
			capsules[c].A = ToFrostbite( pose[bone].PointToWorld( a ) ) / Metre; capsules[c].B = ToFrostbite( pose[bone].PointToWorld( b ) ) / Metre;
		}
		var world = WorldTransform;
		// rows: where Frostbite's world axes point in the cloth's space
		SysVec3 Local( Vector3 direction ) => ToFrostbite( world.Rotation.Inverse * direction );
		SysVec3 x = Local( MeshSetModelLoader.ToSbox( SysVec3.UnitX ) ), y = Local( MeshSetModelLoader.ToSbox( SysVec3.UnitY ) ), z = Local( MeshSetModelLoader.ToSbox( SysVec3.UnitZ ) );
		var toLocal = new SysMatrix( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1 );
		var gravity = SysVec3.TransformNormal( Cloth.Data.Gravity, toLocal );
		var air = wind?.At( Time.Now, ToFrostbite( world.Position ) / Metre, Cloth.Data.WindScale * FrostbiteCloth.WindShare, toLocal ) ?? default; air.Time = Time.Now;
		var s = simulation; s.Anchors = anchors; s.Normals = normals; s.Capsules = capsules;
		// carried about by the character's root: what hangs free is, for now, where it was in the world. A jump of the root or of the body in its
		// own space (a clip starting over somewhere else) puts the cloth where the body has it.
		if ( !started || jump > 1 ) s.Place( anchors );
		else if ( world != last )
		{
			SysVec3 From( Vector3 point ) => ToFrostbite( world.PointToLocal( last.PointToWorld( point ) ) ) / Metre;
			var o = From( Vector3.Zero ); SysVec3 a = From( MeshSetModelLoader.ToSbox( SysVec3.UnitX ) * Metre ) - o, b = From( MeshSetModelLoader.ToSbox( SysVec3.UnitY ) * Metre ) - o, c = From( MeshSetModelLoader.ToSbox( SysVec3.UnitZ ) * Metre ) - o;
			if ( o.Length() > 2 ) s.Place( anchors ); else s.Moved( new SysMatrix( a.X, a.Y, a.Z, 0, b.X, b.Y, b.Z, 0, c.X, c.Y, c.Z, 0, o.X, o.Y, o.Z, 1 ) );
		}
		last = world; started = true;
		s.Advance( MathF.Min( dt, 0.1f ), gravity, air ); s.Pose( 1 );
		Show();
	}

	void Show()
	{
		if ( shown.IsValid() ) shown.RenderType = ShadowOnly ? ModelRenderer.ShadowRenderType.ShadowsOnly : ModelRenderer.ShadowRenderType.On;
		if ( !started || !shown.IsValid() || shown.SceneModel is not { } model || !model.IsValid() ) return;
		for ( int b = 0; b < simulation.Centres.Length; b++ )
		{
			var q = simulation.Turns[b];                        // the axes change places, as they do in ToSbox, and so do a rotation's
			model.SetBoneOverride( b, new Transform( MeshSetModelLoader.ToSbox( simulation.Centres[b] ) * Metre, new Rotation( q.Z, q.X, q.Y, q.W ) ) );
		}
	}
}
