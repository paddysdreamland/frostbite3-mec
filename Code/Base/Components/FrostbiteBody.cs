using System;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// A body of physical parts that is pulled along by an animation: each part to where the animation has it, and each joint to how the
/// animation bends it. Both have only so much strength, which is Catalyst's (see <see cref="RagdollMuscles"/>). The living are one all the
/// time, the dead until they are limp.
/// </summary>
sealed class FrostbiteBody
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	/// <summary>A newton metre in s&amp;box's torque, kilograms by units squared by seconds squared (measured: it holds m g r).</summary>
	const float NewtonMetre = Metre * Metre;
	/// <summary>The root is held with at most 1500 newtons (RootDriveHips forwardLimit), which for its ninety kilograms is this much, in metres a second squared.</summary>
	const float Holds = 1500f / 90;
	/// <summary>The same for turning, in radians a second squared. Ours: the game's are strengths of single joints.</summary>
	const float HoldsTurned = 400;

	/// <summary>For trying out: how much stronger the muscles are than Catalyst has them.</summary>
	public static float Strength { get; set; } = 1;

	public sealed class Part { public Rigidbody Body; public BoneCollection.Bone Bone; public Transform Wanted; public Vector3 Goes, Spins, Was, Turned; public bool Seen;
		/// <summary>Where the animation is at the end of this step and of the last, how fast it goes there, and how far off the part was.</summary>
		public Transform End, EndWas; public Vector3 Moves, Rounds, Gap, GapWas; public Rotation Off = Rotation.Identity, OffWas = Rotation.Identity; public bool Known;
		/// <summary>The last poses the animation had, with when that was.</summary>
		public readonly List<(float When, Transform At)> Had = new();
		public Transform At( float when )
		{
			if ( Had.Count == 0 ) return Wanted; if ( when <= Had[0].When ) return Had[0].At;
			for ( int i = 1; i < Had.Count; i++ ) if ( when <= Had[i].When ) { var (a, b) = (Had[i - 1], Had[i]); float share = (when - a.When) / MathF.Max( b.When - a.When, 0.0001f ); return new( Vector3.Lerp( a.At.Position, b.At.Position, share ), Rotation.Slerp( a.At.Rotation, b.At.Rotation, share ) ); }
			return Had[^1].At;
		}
	}
	sealed class Joined { public Joint Joint; public Part Over, Under; public Vector2 Twist; public float Swing; public HingeJoint Hinge; }

	public readonly List<Part> Parts = new(); readonly List<Joined> joints = new(); float sampled; bool fresh = true;
	public Part Hips => Parts.FirstOrDefault( p => p.Bone.Name == "Hips" );
	public bool IsValid => Parts.Count > 0 && Parts[0].Body.IsValid();

	public FrostbiteBody( ModelPhysics doll, Model model )
	{
		var bones = model.Bones.AllBones; foreach ( var b in doll.Bodies ) if ( b.Component.IsValid() ) Parts.Add( new() { Body = b.Component, Bone = bones[b.Bone] } );
		foreach ( var j in doll.Joints )
		{
			var (over, under) = (Parts.FirstOrDefault( p => p.Body == j.Body1.Component ), Parts.FirstOrDefault( p => p.Body == j.Body2.Component )); if ( over is null || under is null || !j.Component.IsValid() ) continue;
			var joint = j.Component; var twist = new Vector2( -180, 180 ); float swing = 180;
			if ( joint is BallJoint ball ) (twist, swing) = (ball.TwistLimit, ball.SwingLimit.y);
			// A knee only bends one way, but the animations turn a forearm in its elbow. So here it is one that turns about the same axis, as far as
			// it may, and lets that axis tilt by as much as the animation does.
			else if ( joint is HingeJoint hinge )
			{
				(twist, swing) = (new( hinge.MinAngle, hinge.MaxAngle ), 0); var (from, to) = (hinge.LocalFrame1, hinge.LocalFrame2); hinge.Enabled = false;
				var free = hinge.AddComponent<BallJoint>( false ); free.Flags |= ComponentFlags.NotSaved | ComponentFlags.NotNetworked; free.Body = hinge.Body; free.Attachment = Joint.AttachmentMode.LocalFrames; free.LocalFrame1 = from; free.LocalFrame2 = to; free.Enabled = true; joint = free;
				joints.Add( new() { Joint = joint, Over = over, Under = under, Twist = twist, Swing = swing, Hinge = hinge } ); continue;
			}
			else continue;
			joints.Add( new() { Joint = joint, Over = over, Under = under, Twist = twist, Swing = swing } );
		}
		// what the model could not carry (MeshSetModelLoader.Ragdolls): where the weight of each part lies, and the hips' lean to the side
		if ( !MeshSetModelLoader.Ragdolls.TryGetValue( model.Name, out var facts ) ) return; Known = true;
		foreach ( var p in Parts ) if ( facts.TryGetValue( p.Bone.Name, out var f ) ) { p.Body.OverrideMassCenter = true; p.Body.MassCenterOverride = f.MassCenter; }
		foreach ( var j in joints ) if ( j.Joint is BallJoint && facts.TryGetValue( j.Under.Bone.Name, out var f ) && f.PlaneMax - f.PlaneMin > 0.5f && f.PlaneMax - f.PlaneMin < 2 * f.Cone - 0.5f ) planes.Add( (j, f.PlaneMin, f.PlaneMax) );
	}

	/// <summary>
	/// Knees and elbows become hinges again, as the game's ragdoll has them: once nothing acts an animation out any more, a knee that could also turn to the
	/// side made the dead look boneless (the user, 2026-12-18, against the local port, whose plain ragdolls have hinges throughout). What the full ragdoll
	/// still has of a muscle there (its strength, Full Ragdoll) holds against their turning, as friction does: s&amp;box lets a joint have either a motor or
	/// friction, and a motor that wants no speed is the friction whose strength is known.
	/// </summary>
	public void Hinges( Func<string, Muscle?> strength )
	{
		foreach ( var j in joints ) if ( j.Hinge.IsValid() && j.Joint is BallJoint { IsValid: true } free )
		{
			free.Enabled = false; free.Destroy();
			if ( strength( j.Under.Bone.Name ) is { } m ) { j.Hinge.Motor = HingeJoint.MotorMode.TargetVelocity; j.Hinge.TargetVelocity = 0; j.Hinge.MaxTorque = m.Swing * Strength * NewtonMetre; }
			j.Hinge.Enabled = true; j.Joint = j.Hinge;
		}
	}

	/// <summary>How much each part slows down by itself, in the air as well: the dead's alone (ours, see CatalystCorpse).</summary>
	public void Slows( float linear, float angular ) { foreach ( var p in Parts ) if ( p.Body.IsValid() ) { p.Body.LinearDamping = linear; p.Body.AngularDamping = angular; } }

	/// <summary>Whether the game's numbers for this ragdoll were found.</summary>
	public bool Known { get; private set; }
	readonly List<(Joined J, float Min, float Max)> planes = new();

	/// <summary>
	/// How far a limb leans: the angle between its own axis and the plane across the joint's second axis, in degrees. The game limits it for the thighs, to
	/// 36 degrees where they may swing 60 forward and back (PlaneMin/MaxAngularLimit); s&amp;box's ball joint has one cone for every way.
	/// </summary>
	public static float Lean( BallJoint ball, Rigidbody over, Rigidbody under, out Vector3 axis )
	{
		var along = (under.WorldRotation * ball.LocalFrame2.Rotation).Up; var across = (over.WorldRotation * ball.LocalFrame1.Rotation).Forward;
		axis = Vector3.Cross( along, across ).Normal; return MathF.Asin( Math.Clamp( Vector3.Dot( along, across ), -1, 1 ) ) * 180 / MathF.PI;
	}

	/// <summary>Holds the thighs within that, the way a joint would: by taking the turn that carries them past it out of their speed. Ours, as the limit is the game's.</summary>
	public void Planes( float step )
	{
		foreach ( var (j, min, max) in planes )
		{
			if ( j.Joint is not BallJoint { IsValid: true } ball || !j.Over.Body.IsValid() || !j.Under.Body.IsValid() ) continue;
			float lean = Lean( ball, j.Over.Body, j.Under.Body, out var axis ), past = lean > max ? lean - max : lean < min ? lean - min : 0; if ( past == 0 || axis.IsNearZeroLength ) continue;
			// turning the limb about the axis leans it further; that it does now, and how fast it should turn back
			float now = Vector3.Dot( j.Under.Body.AngularVelocity - j.Over.Body.AngularVelocity, axis ), back = -past * MathF.PI / 180 / MathF.Max( step, 0.001f ) * 0.8f;
			float change = past > 0 ? MathF.Min( 0, back - now ) : MathF.Max( 0, back - now ); if ( change == 0 ) continue;
			float a = MathF.Max( j.Over.Body.Mass, 0.1f ), b = MathF.Max( j.Under.Body.Mass, 0.1f );
			j.Under.Body.AngularVelocity += axis * (change * a / (a + b)); j.Over.Body.AngularVelocity -= axis * (change * b / (a + b));
		}
	}

	/// <summary>Where the animation has everything now, and how fast it goes there.</summary>
	public void Sample( Func<BoneCollection.Bone, Transform?> where )
	{
		float gone = Time.Now - sampled; sampled = Time.Now; bool known = !fresh && gone is > 0 and < 0.2f; fresh = false;
		foreach ( var p in Parts )
		{
			if ( where( p.Bone ) is not { } at ) continue; at = at.WithScale( 1 ); if ( !known && p.Seen && gone <= 0 ) continue;
			(p.Goes, p.Spins) = known && p.Seen ? ((at.Position - p.Wanted.Position) / gone, Between( p.Wanted.Rotation, at.Rotation ) / gone) : (default, default); p.Wanted = at; p.Seen = true; if ( p.Had.Count > 0 && p.Had[^1].When >= Time.Now ) p.Had.RemoveAt( p.Had.Count - 1 ); p.Had.Add( (Time.Now, at) ); if ( p.Had.Count > 12 ) p.Had.RemoveAt( 0 );
		}
	}

	/// <summary>Puts it where the animation has it.</summary>
	public void Place() { foreach ( var p in Parts ) if ( p.Body.IsValid() ) { p.Body.WorldTransform = p.Wanted; p.Body.Velocity = p.Was = p.Goes; p.Body.AngularVelocity = p.Turned = p.Spins; p.Had.Clear(); p.Known = false; p.Gap = p.GapWas = default; p.Off = p.OffWas = Rotation.Identity; } }

	/// <summary>Whether its hips are farther than this from where they belong, in metres, or a limb twice as far.</summary>
	public bool Strayed( float metres ) => Parts.Any( p => p.Body.IsValid() && p.Gap.Length > (p.Bone.Name == "Hips" ? 1 : 2) * metres * Metre );

	/// <summary>
	/// To be called with every step of the physics, before anything else. The animation goes on from picture to picture and the physics in
	/// steps of their own, so the body is a moment behind it and goes from one pose it has had to the next. To reckon ahead instead, each part
	/// by its own speed, makes poses that no joints allow (measured 2026-12-17: ten centimetres off with every run). How far each part then
	/// was from where it should have been at the end of the last step is what has been done to it.
	/// </summary>
	public void Follow( float step )
	{
		const float Behind = 0.03f; float when = Time.Now + step - Behind; stepped = Time.Now; steps = step;
		foreach ( var p in Parts )
		{
			if ( !p.Body.IsValid() ) continue; var end = p.At( when ); if ( !p.Known ) { p.End = end; (p.Was, p.Turned) = (p.Goes, p.Spins); }
			(p.GapWas, p.OffWas) = (p.Gap, p.Off); if ( p.Known ) (p.Gap, p.Off) = (p.Body.WorldPosition - p.End.Position, p.Body.WorldRotation * p.End.Rotation.Inverse);
			(p.Moves, p.Rounds) = ((end.Position - p.End.Position) / step, Between( p.End.Rotation, end.Rotation ) / step); (p.EndWas, p.End, p.Known) = (p.End, end, true);
		}
	}
	float stepped, steps = 0.02f;

	/// <summary>How far a part has been pushed from where the animation has it, as of now.</summary>
	public (Vector3 Gap, Rotation Off) Pushed( Part p ) { float share = Math.Clamp( (Time.Now - stepped) / steps, 0, 1 ); return (Vector3.Lerp( p.GapWas, p.Gap, share ), Rotation.Slerp( p.OffWas, p.Off, share )); }

	/// <summary>
	/// From 0 to 1, how much of that is to be seen. A few centimetres and degrees are no push, they come from holding it with limited strength;
	/// with them everybody looked limp (the user, 2026-12-17). Where that ends is ours.
	/// </summary>
	public float Away()
	{
		float most = 0; static float Step( float v, float from, float to ) { v = Math.Clamp( (v - from) / (to - from), 0, 1 ); return v * v * (3 - 2 * v); }
		foreach ( var p in Parts ) if ( p.Body.IsValid() ) { var (gap, off) = Pushed( p ); most = MathF.Max( most, MathF.Max( Step( gap.Length / Metre, 0.09f, 0.18f ), Step( off.Angle(), 15, 40 ) ) ); }
		return most;
	}

	/// <summary>Holds it to the animation. It goes along with that by itself; what brings it back to it where it has left it has only so much strength.</summary>
	public void Hold( float step )
	{
		foreach ( var p in Parts )
		{
			if ( !p.Body.IsValid() ) continue;
			var goes = p.Body.Velocity + p.Moves - p.Was; p.Was = p.Moves; var back = (p.End.Position - p.Body.WorldPosition) / step - p.Moves;
			p.Body.Velocity = goes + (back * 0.5f - (goes - p.Moves)).ClampLength( Holds * Metre * step );
			var spins = p.Body.AngularVelocity + p.Rounds - p.Turned; p.Turned = p.Rounds; var round = Between( p.Body.WorldRotation, p.End.Rotation ) / step - p.Rounds;
			p.Body.AngularVelocity = spins + (round * 0.5f - (spins - p.Rounds)).ClampLength( HoldsTurned * step );
		}
	}

	/// <summary>Bends its joints as the animation has them, with the strength each has.</summary>
	public void Flex( Func<string, Muscle?> strength, float step )
	{
		foreach ( var j in joints )
		{
			if ( !j.Joint.IsValid() || j.Joint is not BallJoint ball || !j.Over.Body.IsValid() || !j.Under.Body.IsValid() || !j.Under.Seen || strength( j.Under.Bone.Name ) is not { } m ) continue;
			Limit( j, ball );
			var off = Between( j.Under.Body.WorldRotation, j.Over.Body.WorldRotation * (j.Over.EndWas.Rotation.Inverse * j.Under.EndWas.Rotation) );
			// spring against damping is the speed at which it wants to get there; the strength it may use for that is limited
			ball.Motor = BallJoint.MotorMode.TargetVelocity; ball.MaxTorque = m.Swing * Strength * NewtonMetre; ball.TargetVelocity = j.Under.Rounds - j.Over.Rounds + off * MathF.Min( m.Spring / MathF.Max( m.Damping, 0.1f ), 0.8f / step );
		}
	}

	/// <summary>It bends as far as Catalyst's ragdoll may, or as the animation does where that goes farther, which it does now and then.</summary>
	static void Limit( Joined j, BallJoint ball )
	{
		const float Slack = 8; float twist = 0, swing = 0;
		foreach ( var (over, under) in new[] { (j.Over.EndWas, j.Under.EndWas), (j.Over.End, j.Under.End) } )
		{
			var r = (over.Rotation * ball.LocalFrame1.Rotation).Inverse * (under.Rotation * ball.LocalFrame2.Rotation);
			twist = MathF.Max( twist, MathF.Abs( Degrees( 2 * MathF.Atan2( r.z, r.w ) ) ) + Slack ); swing = MathF.Max( swing, Vector3.GetAngle( Vector3.Up, r.Up ) + Slack );
		} var want = new Vector2( MathF.Min( j.Twist.x, -twist ), MathF.Max( j.Twist.y, twist ) ); float cone = MathF.Max( j.Swing, swing );
		ball.TwistLimitEnabled = ball.SwingLimitEnabled = true; if ( (ball.TwistLimit - want).Length > 1 ) ball.TwistLimit = want; if ( MathF.Abs( ball.SwingLimit.y - cone ) > 1 ) ball.SwingLimit = new Vector2( 0, cone );
	}

	static float Degrees( float radians ) { float d = radians * 180 / MathF.PI % 360; return d > 180 ? d - 360 : d < -180 ? d + 360 : d; }

	/// <summary>Nothing pulls any more, and what is left is too little to hold a leg up.</summary>
	public void Rest( Func<string, Muscle?> strength ) { foreach ( var j in joints ) if ( j.Joint is BallJoint { IsValid: true } ball && strength( j.Under.Bone.Name ) is { } m ) { ball.TargetVelocity = 0; ball.MaxTorque = MathF.Min( m.Swing, 5 ) * 0.2f * NewtonMetre; } }

	public void Gravity( bool on, float scale = 1 ) { foreach ( var p in Parts ) if ( p.Body.IsValid() ) { p.Body.Gravity = on; p.Body.GravityScale = scale; } }

	/// <summary>The turn from one to the other about the world's axes, in radians.</summary>
	public static Vector3 Between( Rotation from, Rotation to )
	{
		var r = to * from.Inverse; if ( r.w < 0 ) r = new Rotation( -r.x, -r.y, -r.z, -r.w ); var axis = new Vector3( r.x, r.y, r.z ); float sin = axis.Length; return sin < 0.00001f ? Vector3.Zero : axis / sin * (2 * MathF.Atan2( sin, r.w ));
	}
}
