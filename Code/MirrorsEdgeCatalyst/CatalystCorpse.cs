using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// What goes on in somebody who has died. The animation they die in plays to its end. Until it has them nearly on the ground the body is
/// still held to it, then it falls by itself, while its joints go on acting the rest out with what strength the dead have, until that is
/// gone as well; then the face goes slack. The bodies are moved where the ragdoll is at home, everybody else sees them move. It is on the
/// object of the body's first mesh, on each machine its own.
/// </summary>
[Alias( "Catalyst.CatalystCorpse" )]
public sealed class CatalystCorpse : Component
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	/// <summary>With its hips this low in the animation it is let go of. The game has a test for the floor under them (Ragdoll.HipsFloor); how it goes is ours.</summary>
	const float Low = 0.45f;

	/// <summary>
	/// How much the parts of the dead slow down by themselves, turning and going, in the air as well (ours). The game's own parts have none, but Havok is not
	/// s&amp;box's physics: with none here they were too floppy and too fast (the user, 2026-12-18).
	/// </summary>
	[ConVar( "mec_ragdoll_damping", Help = "How much the parts of dead enemies slow their turning by themselves (ours; 0 = none, as in the game's data)" )] public static float Damping { get; set; } = 3;
	[ConVar( "mec_ragdoll_drag", Help = "How much the parts of dead enemies slow down by themselves, in the air too (ours; 0 = none, as in the game's data)" )] public static float Drag { get; set; } = 0.3f;

	SkinnedModelRenderer body; MotionClip clip, landing; RagdollMuscles muscles; FrostbiteBody parts; float limpFrom, limpFor, begins, yaw, heard; Vector3 place; bool held, still, resting, falling, hinged; TimeSince born, playing, thudded = 100; float speed; Vector3? hipsWere; Action<float> lands; Action<ClipMoment> marks;
	/// <summary>TimeForCorpse, and whether the freeze keyframes the physics as well (<see cref="EnemyKind.TimeForCorpse"/>); once frozen nothing of it moves on.</summary>
	float freezesAfter = float.MaxValue; bool keyframes, frozen;

	/// <summary>
	/// Where it dies: the place of the body over the ground, and which way the animation had it look at its start. Who dies in the middle of a fall that
	/// ends in a death of its own on the floor (a landing with Ragdoll.ScriptedFullRagdollWeight) goes on with that: it falls as it was falling, its
	/// joints acting the fall out, and acts that landing out where it comes down (the user, 2026-12-18: CollisionEnemyBack_ToDeath, after the backward fall).
	/// </summary>
	internal static void Begin( SkinnedModelRenderer body, MotionClip clip, RagdollMuscles muscles, bool limp, float at, Vector3 place, float yaw, Action<float> lands, Action<ClipMoment> marks, MotionClip landing = null, float freezes = float.MaxValue, bool keyframes = false )
	{
		var c = body.AddComponent<CatalystCorpse>(); c.Flags |= ComponentFlags.NotNetworked | ComponentFlags.NotSaved; c.body = body; c.clip = clip; c.muscles = muscles; c.lands = lands; c.marks = marks; c.born = c.playing = 0; c.heard = c.begins = at; c.place = place; c.yaw = yaw;
		c.freezesAfter = freezes > 0 ? freezes : float.MaxValue; c.keyframes = keyframes;
		// where the game has it marked that nothing is left; without a mark, or in the air, at once
		var mark = clip?.Moments.LastOrDefault( m => m.Name == "Ragdoll" ); (c.limpFrom, c.limpFor) = limp || mark is null ? (float.MinValue, 0) : (mark.At, mark.For); c.held = !limp && mark is not null;
		// in a fall: nothing of it is let go of until the landing says so (its root is, as the game's dead have it: Animation Ragdoll)
		if ( landing is not null ) { c.landing = landing; c.falling = true; c.held = false; (c.limpFrom, c.limpFor) = (float.MaxValue, 0); }
	}

	float Now => body.Sequence.Time;
	bool Played => !falling && (clip is null || !body.IsValid() || Now >= clip.Duration - 0.05f || playing > clip.Duration + 1);

	protected override void OnUpdate()
	{
		if ( !body.IsValid() || !body.SceneModel.IsValid() ) return;
		// TimeForCorpse after its death the animation is switched off (the client brain, 0x1439336D0 -> 0x143981A80), on every machine: the pose stays as it is
		if ( !frozen && born > freezesAfter ) Freeze();
		if ( frozen ) return;
		if ( clip is not null && !Played ) { float now = Now; foreach ( var m in clip.Moments ) if ( m.At > heard && m.At <= now ) marks?.Invoke( m ); heard = now; }
		// It is heard whenever it comes to a stop: from over two metres a second to less, once a second at most (ai_ragdoll_collisionvelocitybased), from three tenths of a second after its death on.
		if ( body.Model.Bones.GetBone( "Hips" ) is { } hips && body.TryGetBoneTransform( hips, out var at ) && Time.Delta > 0 )
		{
			float now1 = hipsWere is { } w ? at.Position.Distance( w ) / Time.Delta / Metre : 0; hipsWere = at.Position; float was = speed; speed += (now1 - speed) * MathF.Min( Time.Delta * 25, 1 );
			if ( born > 0.3f && was >= 2 && speed < 2 && thudded > 1 && Under( at.Position, 0.6f ) ) { thudded = 0; lands?.Invoke( 5 ); }
		}
		if ( !still && !IsProxy ) parts?.Sample( Where );
		if ( still || !Played || born < 1 ) return;
		still = true; body.Sequence.Blending = true; body.Sequence.Looping = false; body.Sequence.Name = "Face_Dead";
	}

	SceneTraceResult Ground( Vector3 at, float metres ) => Scene.Trace.Ray( at, at + Vector3.Down * metres * Metre ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "npc", "player", "ragdoll", "debris" ).Run();
	bool Under( Vector3 at, float metres ) => Ground( at, metres ).Hit;

	/// <summary>Where the animation has a bone: it goes on over the ground, while the object it plays on stays where it died.</summary>
	Transform? Where( BoneCollection.Bone bone )
	{
		if ( !body.TryGetBoneTransformAnimation( bone, out var at ) ) return null; if ( clip is null ) return at;
		float now = Math.Clamp( Now, 0, clip.Duration ); var way = clip.WayAt( now ) - clip.WayAt( begins );
		var moved = new Transform( place + Rotation.FromYaw( yaw ) * new Vector3( way.Z, way.X, 0 ) * Metre, Rotation.FromYaw( yaw + clip.TurnAt( now ) * 180 / MathF.PI ) );
		return moved.ToWorld( body.WorldTransform.WithScale( 1 ).ToLocal( at.WithScale( 1 ) ) );
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy || !body.IsValid() || muscles is null || frozen ) return;
		parts?.Planes( Time.Delta );
		if ( still ) { if ( !resting && parts is not null ) { resting = true; parts.Gravity( true ); Limp(); parts.Rest( b => muscles.Limp.TryGetValue( b, out var m ) ? m : null ); } return; }
		if ( parts is null )
		{
			if ( body.GetComponent<ModelPhysics>() is not { } doll || doll.Bodies.Count == 0 ) return;
			parts = new( doll, body.Model ); parts.Sample( Where ); Weigh();
		}
		if ( !parts.IsValid || parts.Hips is not { } hips ) return;
		if ( !held ) parts.Slows( Drag, Damping );
		// down where the fall ends: its hips as high as a body's that stands there, or it does not get any lower
		if ( falling && (Under( hips.Body.WorldPosition, 1 ) || playing > 1 && speed < 0.5f) ) Lands( hips );
		float gone = limpFrom > float.MinValue ? Math.Clamp( (Now - limpFrom) / MathF.Max( limpFor, 0.01f ), 0, 1 ) : 1;
		// nearly down, stopped by something, or with nothing under it
		if ( held && (gone > 0 || hips.Wanted.Position.z < place.z + Low * Metre || hips.Body.WorldPosition.Distance( hips.Wanted.Position ) > 0.5f * Metre || !Under( hips.Body.WorldPosition, 2 )) ) { held = false; Weigh(); }
		parts.Follow( Time.Delta ); if ( held ) parts.Hold( Time.Delta ); else if ( !falling && hips.Body.WorldPosition.z < place.z - 0.5f * Metre ) gone = 1;     // fallen off something: there is nothing left to act out
		if ( gone >= 1 ) Limp();
		parts.Flex( b => muscles.Dead.TryGetValue( b, out var dead ) && muscles.Limp.TryGetValue( b, out var limp ) ? Muscle.Between( dead, limp, gone ) : null, Time.Delta );
	}

	/// <summary>The fall is over: what it lands in is acted out on top of the ragdoll as far as the game has it so, from where the hips came down.</summary>
	void Lands( FrostbiteBody.Part hips )
	{
		falling = false; clip = landing; playing = 0; begins = heard = 0; yaw = body.WorldRotation.Yaw();
		var at = hips.Body.WorldPosition; place = Ground( at, 1.5f ) is { Hit: true } floor ? floor.EndPosition : at;
		var mark = clip.Moments.LastOrDefault( m => m.Name == "Ragdoll" ); (limpFrom, limpFor) = mark is null ? (float.MinValue, 0) : (mark.At, mark.For);
		body.Sequence.Blending = true; body.Sequence.Looping = false; body.Sequence.Name = clip.Name; body.PlaybackRate = 1;
	}

	/// <summary>
	/// TimeForCorpse is over. The animation stops where it is (the ANT animatable's updating switched off, the locomotor told Shutdown), so the joints keep
	/// the last pose they were given; where the blueprint says so (the gunmen's: SetKeyframed) its parts stop moving altogether, where the ragdoll is at home.
	/// </summary>
	void Freeze()
	{
		frozen = true; body.PlaybackRate = 0;
		if ( !keyframes || IsProxy || body.GetComponent<ModelPhysics>() is not { } doll ) return;
		foreach ( var b in doll.Bodies ) if ( b.Component is { } rb && rb.IsValid() ) { rb.Velocity = 0; rb.AngularVelocity = 0; rb.MotionEnabled = false; }
	}

	/// <summary>Nothing is acted out any more: knees and elbows are the game's hinges from now on.</summary>
	void Limp() { if ( hinged || parts is null ) return; hinged = true; parts.Hinges( b => muscles.Limp.TryGetValue( b, out var m ) ? m : null ); }

	/// <summary>
	/// Held, it has no weight. Let go, it falls as everything else in s&amp;box does, which is more than twice as hard as the real world: falling by the real
	/// one, as it did until 2026-12-18, it sank down slowly next to everything else and looked weightless (the user, against the local port's plain ragdolls).
	/// </summary>
	void Weigh() => parts.Gravity( !held );
}
