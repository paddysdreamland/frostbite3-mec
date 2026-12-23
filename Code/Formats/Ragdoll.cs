using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>A body of a ragdoll, on a bone.</summary>
public sealed class RagdollBody
{
	public string Bone; public float Mass, Friction, Restitution;
	/// <summary>Where its weight lies, in its own space and metres (CenterOfMass: the game gives it, it does not work it out from the shapes).</summary>
	public Vector3 MassCenter;
	/// <summary>Where it lies on the standing character, in metres.</summary>
	public Matrix4x4 Place;
	/// <summary>Round ones and edged ones, in the body's own space.</summary>
	public readonly List<(Vector3 A, Vector3 B, float Radius)> Capsules = new(); public readonly List<Vector3[]> Hulls = new();
}

/// <summary>How two bodies of a ragdoll hold together.</summary>
public sealed class RagdollJoint
{
	public int Parent, Child;
	/// <summary>The joint as either of them sees it, on the standing character: the first axis runs along the limb, the second is the one a knee bends about. At rest both lie on each other.</summary>
	public Matrix4x4 ParentSide, ChildSide;
	public float TwistMin, TwistMax, Cone;
	/// <summary>How far the limb may lean out of the plane across its second axis, either way (PlaneMin/MaxAngularLimit); and what the joint holds against turning (AngularFriction).</summary>
	public float PlaneMin, PlaneMax, Friction;
	/// <summary>Knees and elbows: they only bend about the second axis.</summary>
	public bool Hinge;
}

/// <summary>
/// What is left of somebody when they fall. The enemies share two of these, SentinelPhysics and EnforcerPhysics: physics bodies, and
/// constraints between them that are joined up by the blueprint's links. No file says which bone a body is on, but every body lies
/// exactly where a joint of skeleton_enemy is.
/// </summary>
public sealed class Ragdoll
{
	public readonly List<RagdollBody> Bodies = new(); public readonly List<RagdollJoint> Joints = new();

	public static Ragdoll Read( FrostbiteFileSystem fs, string blueprint, Skeleton skeleton )
	{
		if ( fs.ReadEbx( blueprint ) is not { } p ) return null; var doll = new Ragdoll(); var place = new Dictionary<int, int>(); HavokPhysicsData havok = null;
		foreach ( var o in p.Objects.Where( o => o?.Type == "RigidBodyData" && o["CollisionLayer"]?.ToString().EndsWith( "RagdollLayer" ) == true ) )
		{
			if ( havok is null && o["Asset"] is EbxPointer { Kind: EbxPointerKind.External } asset && fs.EbxByGuid.TryGetValue( asset.FileGuid, out var name ) ) havok = Blueprints.ReadHavok( fs, name );
			int shape = (int)Number( o, "CollisionRootShapeIndex", -1 ); if ( havok is null || shape < 0 || shape >= havok.TopLevelShapes.Count ) continue;
			var at = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ); if ( BoneAt( skeleton, at ) is not { } bone ) continue;
			var body = new RagdollBody { Bone = bone, Mass = Number( o, "Mass", 5 ), Friction = Number( o, "DynamicFriction", 0.6f ), Restitution = Number( o, "Restitution", 0 ), Place = at, MassCenter = o["CenterOfMass"] is EbxObject c ? new( Number( c, "x", 0 ), Number( c, "y", 0 ), Number( c, "z", 0 ) ) : Vector3.Zero }; Shapes( body, havok.TopLevelShapes[shape], Matrix4x4.Identity );
			if ( body.Capsules.Count + body.Hulls.Count == 0 ) continue;
			place[o.Index] = doll.Bodies.Count; doll.Bodies.Add( body );
		}

		int parent = PrefabWiring.Id( "ParentBody" ), child = PrefabWiring.Id( "ChildBody" ); var links = p.Root.List( "LinkConnections" ).OfType<EbxObject>().ToList();
		foreach ( var o in p.Objects.Where( o => o?.Type == "PhysicsRagdollConstraintData" ) )
		{
			int Side( int field ) => links.FirstOrDefault( l => p.Resolve( l["Source"] ) == o && Convert.ToInt32( l["SourceFieldId"] ) == field ) is { } l && p.Resolve( l["Target"] ) is { } b && place.TryGetValue( b.Index, out int i ) ? i : -1;
			int a = Side( parent ), c = Side( child ); if ( a < 0 || c < 0 ) continue;
			var frame = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ); var stance = p.Resolve( o["InitialStanceData"] ) is { } s ? Transforms.LinearTransform( s.Get<EbxObject>( "Transform" ) ) with { Translation = Vector3.Zero } : Matrix4x4.Identity;
			float bend = MathF.Max( MathF.Abs( Number( o, "PlaneMinAngularLimit", 0 ) ), MathF.Abs( Number( o, "PlaneMaxAngularLimit", 0 ) ) );
			doll.Joints.Add( new() { Parent = a, Child = c, ParentSide = frame, ChildSide = stance * frame, TwistMin = Number( o, "TwistMinAngularLimit", 0 ), TwistMax = Number( o, "TwistMaxAngularLimit", 0 ), Cone = Number( o, "ConeAngularLimit", 30 ), Hinge = bend < 0.01f, PlaneMin = Number( o, "PlaneMinAngularLimit", 0 ), PlaneMax = Number( o, "PlaneMaxAngularLimit", 0 ), Friction = Number( o, "AngularFriction", 0 ) } );
		}
		return doll.Bodies.Count > 1 ? doll : null;
	}

	static float Number( EbxObject o, string name, float otherwise ) => o[name] is { } v ? Convert.ToSingle( v ) : otherwise;

	/// <summary>The joint a body lies on. Where several share a place the one turned the same way, and of those the first, which the others hang on.</summary>
	static string BoneAt( Skeleton s, Matrix4x4 at )
	{
		int best = -1; float off = 0;
		for ( int i = 0; i < s.Bones.Length; i++ )
		{
			var m = s.Model[i]; if ( Vector3.Distance( m.Translation, at.Translation ) > 0.002f ) continue;
			float turned = MathF.Abs( m.M11 - at.M11 ) + MathF.Abs( m.M12 - at.M12 ) + MathF.Abs( m.M13 - at.M13 ) + MathF.Abs( m.M21 - at.M21 ) + MathF.Abs( m.M22 - at.M22 ) + MathF.Abs( m.M23 - at.M23 );
			if ( best < 0 || turned < off - 0.01f ) (best, off) = (i, turned);
		}
		return best < 0 ? null : s.Bones[best];
	}

	static void Shapes( RagdollBody body, HkObject shape, Matrix4x4 transform )
	{
		switch ( shape )
		{
			case HkCapsule c: body.Capsules.Add( (Vector3.Transform( new( c.A.X, c.A.Y, c.A.Z ), transform ), Vector3.Transform( new( c.B.X, c.B.Y, c.B.Z ), transform ), c.A.W) ); break;
			case HkStaticCompound all: foreach ( var i in all.Instances ) Shapes( body, i.Shape, Matrix4x4.CreateScale( i.Scale ) * new Matrix4x4( i.Row0.X, i.Row0.Y, i.Row0.Z, 0, i.Row1.X, i.Row1.Y, i.Row1.Z, 0, i.Row2.X, i.Row2.Y, i.Row2.Z, 0, i.Translation.X, i.Translation.Y, i.Translation.Z, 1 ) * transform ); break;
			default: foreach ( var hull in CollisionBuilder.Build( shape ).Hulls ) body.Hulls.Add( Array.ConvertAll( hull.Points, p => Vector3.Transform( p, transform ) ) ); break;
		}
	}
}

/// <summary>How strongly a joint follows the animation: a spring and what brakes it, and the strength it has at most, in newton metres.</summary>
public readonly record struct Muscle( float Spring, float Damping, float Swing, float Twist )
{
	public static Muscle Between( Muscle a, Muscle b, float share ) => new( a.Spring + (b.Spring - a.Spring) * share, a.Damping + (b.Damping - a.Damping) * share, a.Swing + (b.Swing - a.Swing) * share, a.Twist + (b.Twist - a.Twist) * share );
}

/// <summary>
/// The muscles of the enemies' bodies. Catalyst has the body and the animated skeleton apart, and three sets of strengths between them
/// (SentinelPhysicsLayersController): following, with the root held to the skeleton by nearly any force; "animation ragdoll" for the
/// dead, whose root is let go of while their joints still follow the animation; and "full ragdoll", in which next to nothing is left.
/// The user remembered it just so (2026-12-17).
/// </summary>
public sealed class RagdollMuscles
{
	/// <summary>By the bone a joint moves.</summary>
	public readonly Dictionary<string, Muscle> Alive = new(), Dead = new(), Limp = new();

	public static RagdollMuscles Read( AntPackage p, string who )
	{
		var bones = p.Find( "LayoutHierarchyAsset", "MuscleRig" ) is { Valid: true } rig ? rig.Guids( "LayoutAssets" ).Select( p.Find ).Where( l => l.Valid ).Select( l => l.String( "__name" ).Replace( "MuscleRig", "" ) ).ToArray() : []; var made = new RagdollMuscles();
		foreach ( var (set, state) in new[] { (made.Alive, "Follow Animation"), (made.Dead, "Animation Ragdoll"), (made.Limp, "Full Ragdoll") } )
		{
			// eleven for each: velComp, velCompBlend, spring, damping, swingLimit, twistLimit, linSpring, linDamping, forwardLimit, backwardLimit, radialLimit
			if ( p.Find( "MuscleStateControllerAsset", $"{who} Muscle {state}" ) is not { Valid: true } asset || asset.Floats( "RawMuscleData" ) is not { } raw || raw.Length < bones.Length * 11 ) return null;
			for ( int i = 0; i < bones.Length; i++ ) set[bones[i]] = new( raw[i * 11 + 2], raw[i * 11 + 3], raw[i * 11 + 4], raw[i * 11 + 5] );
		}
		return made.Dead.Count > 0 ? made : null;
	}
}
