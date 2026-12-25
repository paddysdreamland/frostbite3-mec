using System;
using System.IO;
using System.Runtime.InteropServices;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.Base;

/// <summary>
/// Builds an s&amp;box model from one MeshSet: LOD0 only for now, one mesh per renderable section,
/// on Catalyst's own materials (LiftedMaterials) or the checker until they are ready. A skinned mesh brings its skeleton, and the people of the
/// crowds their animations and all their LODs; composite meshes still ignore their part transforms.
/// </summary>
public class MeshSetModelLoader( string resName ) : ResourceLoader<GameMount>
{
	/// <summary>Same scale as the me_glass ModelDoc pipeline: Frostbite metres to s&amp;box units.</summary>
	public const float MetresToUnits = 37.5f;

	/// <summary>How much further than the modelled pose a skinned model may reach, in units.</summary>
	internal const float Reach = 0.6f * MetresToUnits;

	protected override object Load() => Make( Host, resName, Path );

	/// <summary>The model itself, which nobody here keeps (GameMount.LoadModel).</summary>
	/// <param name="laid">of a rope put into one shape for good (stiff): what its texture's second coordinate is multiplied by, its length over the modelled one, and its size about its joints</param>
	/// <param name="on">the skeleton of the character it is part of, if it fits: one character has one skeleton, while a part alone can fit several (Plastic's eyes and teeth were put on the heels one)</param>
	internal static Model Make( GameMount host, string resName, string path, IReadOnlyList<MotionClip> motions = null, Ragdoll ragdoll = null, Skeleton skeleton = null, Func<Skeleton, MotionClip> stiff = null, bool follows = false, int only = -1, Skeleton on = null, bool mirror = false, (float Along, float Size)? laid = null )
	{
		var builder = Model.Builder.WithName( path );
		var slots = new List<ModelSlot>();
		var (positions, indices) = AddRenderMeshes( host, builder, resName, slots, null, motions, stiff, follows, only, on, mirror, laid );

		// Lets the editor select and trace against the model. Collision lives on blueprint models.
		if ( indices.Count > 0 )
			builder.AddTraceMesh( positions, indices );
		if ( ragdoll is not null && skeleton is not null ) AddRagdoll( host, builder, ragdoll, skeleton, path );

		return Variations.Remember( builder.Create(), resName, slots );
	}

	/// <summary>
	/// Add one mesh's LOD0 sections to a model, on placeholder materials. Returns every vertex and
	/// index in model space, for trace meshes or a collision fallback.
	/// </summary>
	internal static (List<Vector3> Positions, List<int> Indices) AddRenderMeshes( GameMount host, ModelBuilder builder, string resName, List<ModelSlot> slots, List<ClothPart> cloth = null, IReadOnlyList<MotionClip> motions = null, Func<Skeleton, MotionClip> stiff = null, bool follows = false, int only = -1, Skeleton on = null, bool mirror = false, (float Along, float Size)? laid = null )
	{
		int clothVertices = 0;
		var fs = host.Frostbite;
		var res = fs.Res[resName];
		var meshSet = MeshSet.Read( fs.Read( res ), res.ResMeta );
		var lod = meshSet.Lods[0];
		byte[] Buffer( MeshSetLod l ) => l.ChunkId == Guid.Empty ? l.InlineData : fs.Read( fs.Chunks[l.ChunkId] );
		var buffer = Buffer( lod );

		// The mesh EBX names each section's material; the variation database supplies its textures.
		var meshEbx = fs.ReadEbx( resName );
		var fallback = Material.Load( "materials/default/white.vmat" );
		var tracePositions = new List<Vector3>();
		var traceIndices = new List<int>();
		var skeleton = lod.Type != MeshType.Skinned ? null : on is not null && Skeletons.Fits( on, lod ) ? on : host.Skeletons.Of( lod, resName, buffer );
		// something with joints that is only ever seen in one pose: it is put into that for good, and has no bones then
		Skeleton joints = null; Transform[] into = null;
		if ( skeleton is not null && stiff?.Invoke( skeleton ) is { } pose )
		{
			var stands = skeleton.ToModel( pose.Frames[0] ); joints = skeleton; skeleton = null; into = new Transform[stands.Length];
			for ( int i = 0; i < into.Length; i++ ) into[i] = Moved( joints.Model[i], stands[i], laid?.Size ?? 1 );
		}
		// Somebody nothing animates just now would show the face the head was modelled with, lids and lips drawn apart: they get the calm
		// one for good, skin and bones (user's note 2026-12-17). Not those who follow the bones of somebody animated.
		System.Numerics.Matrix4x4[] calm = null; Transform[] settle = null; FacePoses.Fitted head = null;
		if ( skeleton is not null && !follows && motions is not { Count: > 0 } && Array.IndexOf( skeleton.Bones, "LeftUpEyelid" ) >= 0 && (head = host.FaceOn( resName, skeleton )) is not null )
		{
			var rest = skeleton.Local.ToArray(); head.Put( rest ); calm = skeleton.ToModel( rest ); settle = new Transform[calm.Length];
			for ( int i = 0; i < settle.Length; i++ ) settle[i] = Moved( skeleton.Model[i], calm[i] );
		}
		if ( skeleton is not null ) AddBones( builder, skeleton, calm );
		// hundreds of them walk about at once, so these get their lower levels too
		var clips = skeleton is null ? [] : host.CrowdClips.For( skeleton );
		foreach ( var clip in clips )
		{
			// the clips are for everybody on this skeleton, the face is this one's
			var frames = clip.Frames; if ( head is not null && host.IdleFace is { } idle ) { frames = new System.Numerics.Matrix4x4[clip.Frames.Length][]; for ( int f = 0; f < frames.Length; f++ ) { frames[f] = clip.Frames[f].ToArray(); head.Put( frames[f], idle.At( f / clip.FrameRate, true ) ); } }
			AddClip( builder, clip.Name, clip.FrameRate, frames );
		}
		if ( skeleton is not null ) foreach ( var motion in motions ?? [] ) AddClip( builder, motion.Name, motion.FrameRate, motion.Steady ? motion.Frames : motion.Frames.Concat( Enumerable.Repeat( motion.Frames[^1], (int)(motion.FrameRate * MotionClip.Holds) ) ).ToArray() );

		for ( int level = 0; level < (clips.Count > 0 || motions is { Count: > 0 } ? meshSet.Lods.Count : 1); level++ )
		{
			if ( level > 0 ) { lod = meshSet.Lods[level]; buffer = Buffer( lod ); }
			foreach ( var section in lod.Sections )
			{
				if ( !lod.IsRenderable( section ) ) continue;
				var g = MeshGeometry.Decode( lod, section, buffer );

				var verts = new Vertex[g.Positions.Length];
				var normals = g.Normals ?? FaceNormals( g );
				var sm = meshEbx is null ? null : host.Materials.Resolve( meshEbx, section.MaterialId );
				// The two UV sets the section's shader reads, from the game's input layout: nearly always the first two, but Faith's hair takes its
				// opacity from the third (2026-12-21; set 1 there is a strand column per card, which drew every card as one solid block). A livery on
				// another shader keeps the base material's sets: none of the 709 shaders but the hair reads others.
				var (setA, setB) = LiftedMaterials.Enabled && sm?.ShaderName is { } readBy ? UvSets( readBy ) : (0, 1);
				var uv = g.TexCoords[setA];
				var uv2 = g.TexCoords[setB];
				var uvLight = g.RadiosityUv;
				uint part = (uint)Math.Clamp( section.LightmapPart, 0, 3 ) << 22;
				for ( int i = 0; i < verts.Length; i++ )
				{
					var t = g.Tangents?[i] ?? new System.Numerics.Vector4( 1, 0, 0, 1 );
					verts[i] = new Vertex
					{
						Position = ToSbox( g.Positions[i] ) * MetresToUnits,
						Normal = ToSbox( normals[i] ),
						// Both engines build the second axis as cross( normal, tangent ) x sign, but Catalyst's runs against the
						// texture's v and s&box's along it (measured over 16.5 million triangles: 98.5-99.5%). Passed on as it was,
						// bumps and parallax were reversed along v on every lifted material (user report 2026-12-16).
						Tangent = new Vector4( ToSbox( new System.Numerics.Vector3( t.X, t.Y, t.Z ) ), -t.W ),
						TexCoord = uv is null ? Vector2.Zero : new Vector2( uv[i].X, uv[i].Y * (laid?.Along ?? 1) ),
						// the second set: lifted shaders read it as TEXCOORD1 (2UV, AO and lightmap-style materials)
						TexCoord2 = uv2 is null ? Vector2.Zero : new Vector2( uv2[i].X, uv2[i].Y ),
						// SubMaterialIndex, raw in red: array shaders pick their slice-table entry with it
						Color = new Color32( g.SubMaterial is null ? (byte)0 : g.SubMaterial[i], 0, 0, 255 ),
					};
					if ( uvLight is null ) continue;
					// where the vertex sits in its object's light map rectangle, for mec/lightmap.slangh: 11 + 11 bits and the part
					uint at = (uint)MathF.Round( Math.Clamp( uvLight[i].X, 0, 1 ) * 2047 ) | (uint)MathF.Round( Math.Clamp( uvLight[i].Y, 0, 1 ) * 2047 ) << 11 | part;
					verts[i].Color = new Color32( verts[i].Color.r, (byte)at, (byte)(at >> 8), (byte)(at >> 16) );
				}

				// one part of something that is made of many: a helmet as it is while whole, one of its shards
				if ( only >= 0 && g.BoneIndices is not null )
				{
					var kept = Enumerable.Range( 0, g.Indices.Length / 3 ).Where( t => g.BoneIndices[g.Indices[t * 3]][0] == only ).SelectMany( t => new[] { g.Indices[t * 3], g.Indices[t * 3 + 1], g.Indices[t * 3 + 2] } ).ToArray(); if ( kept.Length == 0 ) continue;
					var used = kept.Distinct().ToArray(); var to = new Dictionary<int, int>(); foreach ( int v in used ) to[v] = to.Count; T[] Keep<T>( T[] all ) => all is null ? null : Array.ConvertAll( used, v => all[v] );
					verts = Keep( verts ); g.Colors = Keep( g.Colors ); g.SubMaterial = Keep( g.SubMaterial ); g.Indices = Array.ConvertAll( kept, v => to[v] );
				}

				if ( into is not null )
				{
					var moves = Skin( g, lod, section, joints );
					for ( int i = 0; i < verts.Length; i++ ) { var t = into[moves[i].Bones.r]; verts[i].Position = t.PointToWorld( verts[i].Position ); verts[i].Normal = t.Rotation * verts[i].Normal; verts[i].Tangent = new Vector4( t.Rotation * new Vector3( verts[i].Tangent.x, verts[i].Tangent.y, verts[i].Tangent.z ), verts[i].Tangent.w ); }
				}
				var skin = skeleton is null ? null : Skin( g, lod, section, skeleton );
				for ( int i = 0; settle is not null && i < verts.Length; i++ )
				{
					var (b, w) = skin[i]; Vector3 at = 0, normal = 0, tangent = 0; var old = new Vector3( verts[i].Tangent.x, verts[i].Tangent.y, verts[i].Tangent.z );
					void By( byte bone, byte weight ) { if ( weight == 0 ) return; float share = weight / 255f; var t = settle[bone]; at += t.PointToWorld( verts[i].Position ) * share; normal += t.Rotation * verts[i].Normal * share; tangent += t.Rotation * old * share; }
					By( b.r, w.r ); By( b.g, w.g ); By( b.b, w.b ); By( b.a, w.a ); int all = w.r + w.g + w.b + w.a; if ( all == 0 ) continue;
					verts[i].Position = at * (255f / all); verts[i].Normal = normal.Normal; verts[i].Tangent = new Vector4( tangent.Normal, verts[i].Tangent.w );
				}
				// A mirrored placement's own copy: reflected across the model's Y (where FrostbiteLevel.ToTransform folds every mirror) with its
				// triangles turned round, so it is placed with a positive scale. s&box keeps a negative scale's reflection but not the facing: the
				// mirrored rooms and panels (616 placements in the city's streamed zones, krugerarms_02_corridor among them) were drawn inside out
				// (user 2026-12-23). The tangent's sign turns too, so the second axis comes out mirrored as well. Not for skinned meshes (none are
				// placed mirrored).
				if ( mirror && skeleton is null )
				{
					for ( int i = 0; i < verts.Length; i++ )
					{
						var (p, n, tg) = (verts[i].Position, verts[i].Normal, verts[i].Tangent);
						verts[i].Position = new Vector3( p.x, -p.y, p.z ); verts[i].Normal = new Vector3( n.x, -n.y, n.z ); verts[i].Tangent = new Vector4( tg.x, -tg.y, tg.z, -tg.w );
					}
					var turned = g.Indices.ToArray(); for ( int k = 0; k + 2 < turned.Length; k += 3 ) (turned[k + 1], turned[k + 2]) = (turned[k + 2], turned[k + 1]); g.Indices = turned;
				}
				// The mesh's own vertex colour, which thirty shaders blend by: the ground of Rezoning picks its gravel, sand and rock with it.
				// It goes in s&box's vertex paint stream, as the colour above is taken (user report 2026-12-16: all of it read as black).
				var paint = g.Colors is null ? null : Array.ConvertAll( g.Colors, c => new Color32( (byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24) ) );
				// Where the mesh comes in variations, its slots stay apart, and there is a second pass if any livery needs one
				var liveries = meshEbx is null ? null : host.Materials.VariationsOf( meshEbx );
				int slot = liveries is { Count: > 0 } ? section.MaterialId : -1;
				bool passForLivery = slot >= 0 && LiftedMaterials.Enabled && liveries.Any( x => host.Materials.Resolve( meshEbx, slot, x )?.ShaderName is { } shader && FrostbiteShaders.PassKindOf( shader ) is not null );

				// One part of the section on Catalyst's own shader, or on the checker until that has been lifted
				void AddLifted( string name, Vertex[] v, int[] indices, int sub, (Color32 Bones, Color32 Weights)[] skin, Color32[] paint )
				{
					Material main, pass = null;
					if ( LiftedMaterials.TryGet( host, sm, name, sub: sub, slot: slot ) is { } lifted )
						(main, pass) = lifted;   // lifted on this machine; a second pass draws the same triangles again
					else if ( LiftedMaterials.Enabled && sm.ShaderName is not null )
					{
						// still being lifted: LiftedMaterials.Sweep swaps the real materials in when it is ready
						main = LiftedMaterials.Checker( host, sm, name, false, sub, slot );
						if ( FrostbiteShaders.PassKindOf( sm.ShaderName ) is not null ) pass = LiftedMaterials.Checker( host, sm, name, true, sub, slot );
					}
					else main = host.Fallback;   // lifting off: the checker
					if ( pass is null && passForLivery ) pass = Material.Create( name + "_pass", "shaders/mec/nodraw.shader" );

					AddMesh( builder, name, main, v, indices, skin, paint, level );
					cloth?.Add( new( name, main, v, indices, clothVertices ) );
					slots.Add( new( main, section.MaterialId, sub, false, name ) );
					if ( pass is null ) return;
					AddMesh( builder, name + "_pass", pass, v, indices, skin, paint, level );
					cloth?.Add( new( name + "_pass", pass, v, indices, clothVertices ) );
					slots.Add( new( pass, section.MaterialId, sub, true, name + "_pass" ) );
				}

				if ( sm is not null && g.SubMaterial is not null && (IsBuildingFamily( sm ) || sm.Arrays.Keys.Any( k => k.EndsWith( "Slice" ) )) )
				{
					// Texture-array materials: the game picks slices per vertex by SubMaterialIndex, which never varies
					// within a triangle. Split the section by it: one mesh and material per sub-material
					// (m_roof -> m_roof_000, m_roof_001, ...).
					foreach ( var group in Enumerable.Range( 0, g.Indices.Length / 3 ).GroupBy( t => (int)g.SubMaterial[g.Indices[t * 3]] ).OrderBy( x => x.Key ) )
					{
						var remap = new Dictionary<int, int>();
						var subVerts = new List<Vertex>(); var subSkin = skin is null ? null : new List<(Color32, Color32)>(); var subPaint = paint is null ? null : new List<Color32>();
						var subIndices = new List<int>( group.Count() * 3 );
						foreach ( var t in group )
							for ( int k = 0; k < 3; k++ )
							{
								int v = g.Indices[t * 3 + k];
								if ( !remap.TryGetValue( v, out var n ) ) { n = subVerts.Count; remap[v] = n; subVerts.Add( verts[v] ); subSkin?.Add( skin[v] ); subPaint?.Add( paint[v] ); }
								subIndices.Add( n );
							}
						AddLifted( $"{section.MaterialName}_{group.Key:000}", subVerts.ToArray(), subIndices.ToArray(), group.Key, subSkin?.ToArray(), subPaint?.ToArray() );
					}
				}
				else if ( sm is not null ) AddLifted( section.MaterialName, verts, g.Indices, -1, skin, paint );
				else
				{
					AddMesh( builder, section.MaterialName, fallback, verts, g.Indices, skin, paint, level );
					cloth?.Add( new( section.MaterialName, fallback, verts, g.Indices, clothVertices ) );
				}
				clothVertices += verts.Length;

				if ( level > 0 ) continue;
				int baseIndex = tracePositions.Count;
				tracePositions.AddRange( verts.Select( v => v.Position ) );
				traceIndices.AddRange( g.Indices.Select( i => i + baseIndex ) );
			}
		}

		return (tracePositions, traceIndices);
	}

	/// <summary>The UV sets a shader reads (FrostbiteShaders.UvSetsOf); the first two when the shader lists are not to be had.</summary>
	static (int, int) UvSets( string shader )
	{
		try { var (a, b) = FrostbiteShaders.UvSetsOf( shader ); return (Math.Clamp( a, 0, 7 ), Math.Clamp( b, 0, 7 )); }
		catch ( InvalidOperationException ) { return (0, 1); }
	}

	/// <summary>
	/// Frostbite is Y-up with Z forward; s&amp;box is Z-up with X forward. (x, y, z) -> (z, x, y) is a
	/// rotation, not a mirror, so triangle winding and tangent signs carry over unchanged.
	/// </summary>
	/// <summary>
	/// Catalyst's building family (ss_buildingarray, ss_buildingarray02): split by SubMaterialIndex like every material with slice
	/// tables, also where a material sets none (its slices are 0 then, as the game's zero-filled constants give).
	/// </summary>
	static bool IsBuildingFamily( SectionMaterial sm ) =>
		sm.ShaderName is { } s && (s.EndsWith( "/ss_buildingarray", StringComparison.OrdinalIgnoreCase ) || s.EndsWith( "/ss_buildingarray02", StringComparison.OrdinalIgnoreCase ));

	internal static Vector3 ToSbox( System.Numerics.Vector3 v ) => new( v.Z, v.X, v.Y );

	/// <summary>
	/// A skeleton's bones in s&amp;box axes and units. In the model's space: the documentation of AddBone says relative to the parent,
	/// but skinning takes these as they are (the official id Tech 3 mount says so too). Animation frames are relative.
	/// </summary>
	static void AddBones( ModelBuilder builder, Skeleton skeleton, System.Numerics.Matrix4x4[] stands = null )
	{
		for ( int i = 0; i < skeleton.Bones.Length; i++ )
		{
			var t = FrostbiteLevel.ToTransform( (stands ?? skeleton.Model)[i] );
			builder.AddBone( skeleton.Bones[i], t.Position, t.Rotation, skeleton.Parents[i] < 0 ? null : skeleton.Bones[skeleton.Parents[i]] );
		}
	}

	/// <summary>What a body of a model's ragdoll has that a model cannot carry: where its weight lies, in the bone's space and units, and how far the limb may lean out of its joint's plane, if that is less than its cone.</summary>
	internal sealed record RagdollFacts( Vector3 MassCenter, float PlaneMin, float PlaneMax, float Cone );
	/// <summary>By model and bone.</summary>
	internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, RagdollFacts>> Ragdolls = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The grips and bounces the parts of the game's two ragdolls have (SentinelPhysics, EnforcerPhysics: friction 0.5 to 1, restitution 0 to 0.2). A model
	/// takes a surface only by its name, so each pair is one of the mount's resources (RagdollSurfaceLoader).
	/// </summary>
	internal static readonly float[] Grips = [0.5f, 0.6f, 0.75f, 1], Bounces = [0, 0.1f, 0.2f];
	internal static string FleshPath( float friction, float restitution ) => $"surfaces/ragdoll_{MathF.Round( friction * 100 )}_{MathF.Round( restitution * 100 )}.surface";
	/// <summary>A surface for a ragdoll's part: s&amp;box's flesh for what is heard and seen of it, with the part's own grip and bounce from the game.</summary>
	static Surface Flesh( GameMount host, float friction, float restitution )
	{
		float f = Grips.MinBy( g => MathF.Abs( g - friction ) ), r = Bounces.MinBy( b => MathF.Abs( b - restitution ) );
		return GameResource.Load<Surface>( $"mount://{host.Ident}/{FleshPath( f, r )}" );
	}

	/// <summary>What the character falls down as: s&amp;box makes its NPCs' corpses from the bodies of the model. Mass, grip, bounce, no damping and no friction in the joints are the game's numbers.</summary>
	static void AddRagdoll( GameMount host, ModelBuilder builder, Ragdoll doll, Skeleton skeleton, string path )
	{
		var facts = new Dictionary<string, RagdollFacts>( StringComparer.OrdinalIgnoreCase );
		static Vector3 Units( System.Numerics.Vector3 v ) => ToSbox( v ) * MetresToUnits;
		var bones = doll.Bodies.Select( b => FrostbiteLevel.ToTransform( skeleton.Model[Array.IndexOf( skeleton.Bones, b.Bone )] ).WithScale( 1 ) ).ToList();
		for ( int i = 0; i < doll.Bodies.Count; i++ )
		{
			var b = doll.Bodies[i]; var bone = bones[i]; Vector3 Own( System.Numerics.Vector3 p ) => bone.PointToLocal( Units( System.Numerics.Vector3.Transform( p, b.Place ) ) );
			var body = builder.AddBody( b.Mass, Flesh( host, b.Friction, b.Restitution ) ?? Surface.FindByName( "flesh" ), b.Bone ).SetBindPose( bone ).SetDamping( 0, 0 );
			var plane = doll.Joints.FirstOrDefault( j => j.Child == i ); facts[b.Bone] = new( Own( b.MassCenter ), plane?.PlaneMin ?? 0, plane?.PlaneMax ?? 0, plane?.Cone ?? 180 );
			foreach ( var (from, to, radius) in b.Capsules ) body.AddCapsule( new Capsule( Own( from ), Own( to ), radius * MetresToUnits ) );
			foreach ( var hull in b.Hulls ) body.AddHull( hull.Select( Own ).ToArray().AsSpan() );
		}
		foreach ( var j in doll.Joints )
		{
			// s&box turns about the third axis of a joint: along the limb for one that swings, across it for a knee
			Transform Side( System.Numerics.Matrix4x4 m, int body )
			{
				var along = ToSbox( new( m.M11, m.M12, m.M13 ) ); var across = ToSbox( new( m.M21, m.M22, m.M23 ) );
				return bones[body].ToLocal( new Transform( Units( m.Translation ), j.Hinge ? Rotation.LookAt( along, across ) : Rotation.LookAt( across, along ) ) );
			}
			var (parent, child) = (Side( j.ParentSide, j.Parent ), Side( j.ChildSide, j.Child ));
			if ( j.Hinge ) builder.AddHingeJoint( j.Parent, j.Child, parent, child ).WithTwistLimit( -j.Cone, j.Cone ).WithFriction( j.Friction );
			else builder.AddBallJoint( j.Parent, j.Child, parent, child ).WithSwingLimit( j.Cone ).WithTwistLimit( j.TwistMin, j.TwistMax ).WithFriction( j.Friction );
		}
		Ragdolls[path] = facts;
	}

	/// <summary>What takes a vertex along when a bone goes from one place to another.</summary>
	static Transform Moved( System.Numerics.Matrix4x4 from, System.Numerics.Matrix4x4 to, float size = 1 )
	{
		var was = FrostbiteLevel.ToTransform( from ).WithScale( 1 ); var now = FrostbiteLevel.ToTransform( to ).WithScale( 1 ); var turn = now.Rotation * was.Rotation.Inverse;
		return new( now.Position - turn * was.Position * size, turn, size );
	}

	/// <summary>An animation, under Catalyst's name for it.</summary>
	static void AddClip( ModelBuilder builder, string name, float rate, System.Numerics.Matrix4x4[][] frames )
	{
		var animation = builder.AddAnimation( name, rate ).WithLooping( true ); var frame = new Transform[frames[0].Length];
		foreach ( var pose in frames )
		{
			for ( int i = 0; i < frame.Length; i++ ) frame[i] = FrostbiteLevel.ToTransform( pose[i] );
			animation.AddFrame( frame.AsSpan() );
		}
	}

	/// <summary>
	/// Which bones move each vertex. Catalyst has up to eight a vertex, s&amp;box four: the strongest stay.
	/// </summary>
	static (Color32 Bones, Color32 Weights)[] Skin( SectionGeometry g, MeshSetLod lod, MeshSetSection section, Skeleton skeleton )
	{
		var skin = new (Color32, Color32)[g.Positions.Length];
		Span<int> bone = stackalloc int[4]; Span<float> weight = stackalloc float[4];
		for ( int v = 0; v < skin.Length; v++ )
		{
			bone.Clear(); weight.Clear();
			for ( int k = 0; g.BoneWeights is not null && g.BoneIndices is not null && k < g.BoneWeights[v].Length; k++ )
			{
				float w = g.BoneWeights[v][k]; int moves = lod.BoneOf( section, g.BoneIndices[v][k] );
				if ( w <= 0 || moves < 0 || moves >= skeleton.Bones.Length ) continue;
				int at = 4; while ( at > 0 && weight[at - 1] < w ) at--;
				if ( at == 4 ) continue;
				for ( int j = 3; j > at; j-- ) { weight[j] = weight[j - 1]; bone[j] = bone[j - 1]; }
				weight[at] = w; bone[at] = moves;
			}
			skin[v] = Weigh( bone, weight );
		}
		return skin;
	}

	/// <summary>Four bones and their weights as a vertex has them: whole 255ths that add up to one, the rounding on the first.</summary>
	internal static (Color32 Bones, Color32 Weights) Weigh( ReadOnlySpan<int> bone, ReadOnlySpan<float> weight )
	{
		float sum = weight[0] + weight[1] + weight[2] + weight[3]; int rest = 255; Span<int> part = stackalloc int[4];
		for ( int k = 1; k < 4; k++ ) rest -= part[k] = sum > 0 ? (int)MathF.Round( weight[k] / sum * 255 ) : 0;
		part[0] = rest;
		return (new Color32( (byte)bone[0], (byte)bone[1], (byte)bone[2], (byte)bone[3] ), new Color32( (byte)part[0], (byte)part[1], (byte)part[2], (byte)part[3] ));
	}

	internal static void AddMesh( ModelBuilder builder, string name, Material material, Vertex[] verts, int[] indices, (Color32 Bones, Color32 Weights)[] skin, Color32[] paint, int level, float room = 0 )
	{
		var mesh = new Mesh( name, material );
		if ( skin is null && paint is null ) mesh.CreateVertexBuffer( verts.Length, verts.AsSpan() );
		else if ( skin is null )
		{
			var painted = new PaintedVertex[verts.Length];
			for ( int i = 0; i < painted.Length; i++ )
				painted[i] = new() { Position = verts[i].Position, Normal = verts[i].Normal, Tangent = verts[i].Tangent, TexCoord = verts[i].TexCoord, TexCoord2 = verts[i].TexCoord2, Paint = paint[i], Color = verts[i].Color };
			mesh.CreateVertexBuffer( painted.Length, painted.AsSpan() );
		}
		else if ( paint is not null )
		{
			var both = new PaintedSkinnedVertex[verts.Length];
			for ( int i = 0; i < both.Length; i++ )
				both[i] = new() { Position = verts[i].Position, Normal = verts[i].Normal, Tangent = verts[i].Tangent, TexCoord = verts[i].TexCoord, TexCoord2 = verts[i].TexCoord2, Paint = paint[i], Color = verts[i].Color, Bones = skin[i].Bones, Weights = skin[i].Weights };
			mesh.CreateVertexBuffer( both.Length, both.AsSpan() );
		}
		else
		{
			var skinned = new SkinnedVertex[verts.Length];
			for ( int i = 0; i < skinned.Length; i++ )
				skinned[i] = new() { Position = verts[i].Position, Normal = verts[i].Normal, Tangent = verts[i].Tangent, TexCoord = verts[i].TexCoord, TexCoord2 = verts[i].TexCoord2, Color = verts[i].Color, Bones = skin[i].Bones, Weights = skin[i].Weights };
			mesh.CreateVertexBuffer( skinned.Length, skinned.AsSpan() );
		}
		mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
		var bounds = BBox.FromPoints( verts.Select( v => v.Position ) );
		// What is added here Size takes off again. Arms reach out, and people who chat stand beside their middle; but nobody reaches below the floor, and what is spawned is put down by its bounds
		if ( skin is not null ) bounds = new BBox( bounds.Mins - new Vector3( Reach, Reach, 1 ), bounds.Maxs + Reach );
		if ( room > 0 ) bounds = bounds.Grow( room );              // cloth swings all ways
		mesh.Bounds = bounds;
		builder.AddMesh( mesh, level );
	}

	/// <summary>How large it really is as it was modelled, without the room something with bones is given to move in.</summary>
	internal static BBox Size( Model model )
	{
		var b = model.Bounds; if ( model.BoneCount == 0 ) return b; var (least, most) = (b.Mins + new Vector3( Reach, Reach, 1 ), b.Maxs - Reach);
		return least.x < most.x && least.y < most.y && least.z < most.z ? new( least, most ) : b;
	}

	static System.Numerics.Vector3[] FaceNormals( SectionGeometry g )
	{
		var n = new System.Numerics.Vector3[g.Positions.Length];
		for ( int i = 0; i < g.Indices.Length; i += 3 )
		{
			int a = g.Indices[i], b = g.Indices[i + 1], c = g.Indices[i + 2];
			var face = System.Numerics.Vector3.Cross( g.Positions[b] - g.Positions[a], g.Positions[c] - g.Positions[a] );
			n[a] += face; n[b] += face; n[c] += face;
		}
		for ( int i = 0; i < n.Length; i++ )
			n[i] = n[i].LengthSquared() > 0 ? System.Numerics.Vector3.Normalize( n[i] ) : System.Numerics.Vector3.UnitY;
		return n;
	}

	[StructLayout( LayoutKind.Sequential )]
	internal struct Vertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.Tangent] public Vector4 Tangent;
		[VertexLayout.TexCoord] public Vector2 TexCoord;
		[VertexLayout.TexCoord( 1 )] public Vector2 TexCoord2;
		[VertexLayout.Color] public Color32 Color;
	}

	[StructLayout( LayoutKind.Sequential )]
	struct PaintedVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.Tangent] public Vector4 Tangent;
		[VertexLayout.TexCoord] public Vector2 TexCoord;
		[VertexLayout.TexCoord( 1 )] public Vector2 TexCoord2;
		[VertexLayout.TexCoord( 4 )] public Color32 Paint;
		[VertexLayout.Color] public Color32 Color;
	}

	[StructLayout( LayoutKind.Sequential )]
	struct PaintedSkinnedVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.Tangent] public Vector4 Tangent;
		[VertexLayout.TexCoord] public Vector2 TexCoord;
		[VertexLayout.TexCoord( 1 )] public Vector2 TexCoord2;
		[VertexLayout.TexCoord( 4 )] public Color32 Paint;
		[VertexLayout.Color] public Color32 Color;
		[VertexLayout.BlendIndices] public Color32 Bones;
		[VertexLayout.BlendWeight] public Color32 Weights;
	}

	[StructLayout( LayoutKind.Sequential )]
	struct SkinnedVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.Tangent] public Vector4 Tangent;
		[VertexLayout.TexCoord] public Vector2 TexCoord;
		[VertexLayout.TexCoord( 1 )] public Vector2 TexCoord2;
		[VertexLayout.Color] public Color32 Color;
		[VertexLayout.BlendIndices] public Color32 Bones;
		[VertexLayout.BlendWeight] public Color32 Weights;
	}
}
