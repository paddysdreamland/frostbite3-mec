using System;
using System.Linq;
using Sandbox;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Its body while it lives. In Catalyst that is not the animation but a body of its own, held to the animated skeleton with a strength
// that has an end: what is in the way stops it, what hits it moves it, and when it dies or is thrown over nothing has to begin anew.
// Here it is a second set of the ragdoll's parts that nobody sees; what is seen is the animation, moved by as much as the parts have been.
public sealed partial class CatalystEnemy
{
	GameObject living; FrostbiteBody parts; bool fresh; TimeUntil lookRound;
	/// <summary>With its hips farther than this from where they belong, in metres, it is put there: it has been moved, or is stuck.</summary>
	const float TooFar = 0.6f;
	bool Physical => living.IsValid() && parts is { IsValid: true };

	/// <summary>Only near somebody: from afar it cannot be told, and it costs something.</summary>
	bool Near()
	{
		bool Close( Vector3 at ) => at.Distance( WorldPosition ) < (Physical ? 30 : 25) * Metre;
		return Scene.Camera.IsValid() && Close( Scene.Camera.WorldPosition ) || Scene.GetAllComponents<PlayerController>().Any( p => Close( p.WorldPosition ) );
	}

	void Embody()
	{
		if ( IsProxy || Application.IsHeadless || !Renderer.IsValid() || !Renderer.SceneModel.IsValid() ) return;
		if ( IsGoneLimp || Health < 1 ) { Disembody(); return; }
		if ( lookRound ) { lookRound = 0.5f; if ( !Near() ) { Disembody(); return; } if ( !Physical ) Build(); foreach ( var e in Scene.GetAllComponents<CatalystEnemy>() ) if ( e.WorldPosition.Distance( WorldPosition ) < 3 * Metre ) Pass( e ); }
	}

	/// <summary>Not seen unless something holds or pushes it: from 0 to 1 how much of the body's own place counts.</summary>
	float own;
	readonly Dictionary<string, Transform> played = new(); readonly List<(SkinnedModelRenderer Part, (int Bone, string With)[] Bones)> carried = new(); BoneCollection.Bone[] limbs;

	/// <summary>
	/// What is seen. The animation, as it is at this moment; its feet put on the floor; and on top of that how far the body has been pushed away
	/// from it, if it has. To show the body itself, as this did at first, is to show everything a little late and a little slack.
	/// </summary>
	void Stands()
	{
		bool near = Scene.Camera.IsValid() && Scene.Camera.WorldPosition.Distance( WorldPosition ) < 30 * Metre; if ( !Physical && (!near || !FeetOnFloor) && aimsBy <= 0 ) { own = 0; return; }
		if ( limbs is null ) FindLimbs(); if ( limbs.Length == 0 ) return;
		played.Clear(); pose.Clear(); foreach ( var b in limbs ) if ( Renderer.TryGetBoneTransformAnimation( b, out var at ) ) played[b.Name] = pose[b.Name] = at.WithScale( 1 ); Raise( pose );
		feet.Plant( pose, WorldPosition, going.Length, at => Floor( at ) is { Hit: true } floor && MathF.Abs( floor.EndPosition.z - WorldPosition.z ) < FrostbiteFeet.Reaches * Metre ? (floor.EndPosition.z, floor.Normal) : null, Blocked, FeetOnFloor && fall == Falls.No && !IsAirborne, Time.Delta );
		if ( Physical )
		{
			parts.Sample( b => pose.TryGetValue( b.Name, out var at ) ? at : null ); if ( fresh || parts.Strayed( TooFar ) ) { parts.Place(); own = 0; } fresh = false;
			// at once when it is struck, and slowly back
			float away = parts.Away(); own = away > own ? MathF.Min( own + Time.Delta / 0.04f, away ) : MathF.Max( own - Time.Delta / 0.35f, away );
			if ( own > 0.001f ) foreach ( var p in parts.Parts ) if ( p.Body.IsValid() && pose.TryGetValue( p.Bone.Name, out var at ) ) { var (gap, off) = parts.Pushed( p ); pose[p.Bone.Name] = new( at.Position + gap * own, Rotation.Slerp( Rotation.Identity, off, own ) * at.Rotation ); }
		}
		else own = 0;
		bool same = true; foreach ( var (name, at) in pose ) if ( played[name].Position.DistanceSquared( at.Position ) > 0.0004f || played[name].Rotation.Distance( at.Rotation ) > 0.1f ) { same = false; break; } if ( same ) return;
		foreach ( var (part, bones) in carried )
		{
			if ( !part.IsValid() || part.SceneModel is not { } shown || !shown.IsValid() ) continue;
			foreach ( var (i, with) in bones ) if ( pose.TryGetValue( with, out var to ) && played.TryGetValue( with, out var from ) ) { var t = shown.GetBoneWorldTransform( i ); var turn = to.Rotation * from.Rotation.Inverse; shown.SetBoneWorldTransform( i, t with { Position = to.Position + turn * (t.Position - from.Position), Rotation = turn * t.Rotation } ); }
		}
	}

	float? Blocked( Vector3 from, Vector3 to ) => Clear( Scene.Trace.Ray( from, to ), "npc", "player" ).Run() is { Hit: true, StartedSolid: false } hit ? hit.Distance : null;

	/// <summary>The bones that have a part of the body, and the toes; and with which of them every other bone goes, in all it wears.</summary>
	void FindLimbs()
	{
		var names = (Renderer.Model.Physics?.Parts.Select( p => p.BoneName ) ?? []).ToHashSet(); limbs = Renderer.Model.Bones.AllBones.Where( b => names.Contains( b.Name ) || b.Name.EndsWith( "ToeBase" ) || aimed?.Contains( b ) == true ).ToArray(); if ( names.Count == 0 ) limbs = []; carried.Clear(); names = limbs.Select( b => b.Name ).ToHashSet();
		foreach ( var part in Renderer.GameObject.Parent.GetComponentsInChildren<SkinnedModelRenderer>() )
		{
			if ( part.Model is not { } m ) continue; var all = new List<(int, string)>(); foreach ( var bone in m.Bones.AllBones ) for ( var up = bone; up is not null; up = up.Parent ) if ( names.Contains( up.Name ) ) { all.Add( (bone.Index, up.Name) ); break; }
			carried.Add( (part, all.ToArray()) );
		}
	}

	readonly FrostbiteFeet feet = new(); readonly Dictionary<string, Transform> pose = new();
	/// <summary>For trying out: whether their feet follow the floor.</summary>
	[ConVar( "mec_feet", Help = "Whether the enemies' feet follow stairs and slopes" )] public static bool FeetOnFloor { get; set; } = true;

	protected override void OnFixedUpdate()
	{
		base.OnFixedUpdate(); if ( !Physical ) return; parts.Follow( Time.Delta ); parts.Hold( Time.Delta );
		// its muscles hold the joints as they are, so that a blow to an arm is one to all of it
		if ( EnemyClips.Muscles( family ?? "" ) is { } muscles ) parts.Flex( b => muscles.Alive.TryGetValue( b, out var m ) ? m : null, Time.Delta );
	}

	void Build()
	{
		Disembody(); if ( Renderer.Model?.Physics is not { Parts.Count: > 1 } ) return;
		living = new GameObject( GameObject, true, "living" ) { NetworkMode = NetworkMode.Never }; living.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked; living.Tags.Add( "ragdoll" ); living.WorldTransform = Renderer.WorldTransform;
		var doll = living.AddComponent<ModelPhysics>( false ); doll.Model = Renderer.Model; doll.IgnoreRoot = true; doll.Enabled = true; parts = new( doll, Renderer.Model ); if ( !parts.IsValid ) { Disembody(); return; }
		parts.Gravity( false ); foreach ( var p in parts.Parts ) p.Body.EnableImpactDamage = false;
		// its feet stand where the animation puts them, and its limbs may lie against it as they do there
		foreach ( var p in parts.Parts ) if ( p.Bone.Name.EndsWith( "Foot" ) ) foreach ( var c in p.Body.GetComponents<Collider>() ) c.Enabled = false;
		for ( int i = 0; i < parts.Parts.Count; i++ ) for ( int k = i + 1; k < parts.Parts.Count; k++ ) Pass( parts.Parts[i].Body.GameObject, parts.Parts[k].Body.GameObject );
		fresh = true; passed.Clear(); Pass( this );
	}

	readonly HashSet<CatalystEnemy> passed = new();
	/// <summary>The upright capsule s&amp;box moves somebody by is not a body: their own does not count for the parts, and nobody else's of them either.</summary>
	void Pass( CatalystEnemy whose ) { if ( !passed.Add( whose ) || whose.GetComponent<Rigidbody>() is null ) return; foreach ( var p in parts.Parts ) Pass( p.Body.GameObject, whose.GameObject ); }
	static void Pass( GameObject a, GameObject b ) { if ( !a.IsValid() || !b.IsValid() ) return; var f = a.AddComponent<PhysicsFilter>( false ); f.Flags |= ComponentFlags.NotSaved | ComponentFlags.NotNetworked; f.Body = b; f.Enabled = true; }

	void Disembody() { if ( living.IsValid() ) living.Destroy(); living = null; if ( parts is null ) return; parts = null; if ( Renderer.IsValid() && Renderer.SceneModel.IsValid() ) Renderer.SceneModel.ClearBoneOverrides(); }

	/// <summary>A blow moves what it lands on, whether it makes it stumble or not.</summary>
	void Jolt( Vector3 at, Vector3 away, float metres )
	{
		if ( !Physical || at.IsNearZeroLength ) return; var hit = parts.Parts.Where( p => p.Body.IsValid() ).MinBy( p => p.Body.WorldPosition.Distance( at ) ); if ( hit is not null ) hit.Body.Velocity += away.Normal * metres * Metre;
	}
}
