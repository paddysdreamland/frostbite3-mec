using System;
using System.Linq;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The slide she has no say in (UncontrollableSlide), from the game's code and data (traced 2026-12-24):
// - the volumes (PamUncontrollableSlideEntity) and the kernel a0350800, every update: IsInVolume at her place; Start.Timestamp and StartPosition
//   stand still while she is in one with a floor under her, else they are now and here; Enter := IsInVolume & 0 < Floor.Normal.y < 0.98 (steeper
//   than 11.5 deg); EnterDelayed := Enter & (more than 0.75 s or 2.5 m since the start); CameraRelativeFloorNormalYaw := the way downhill against
//   her look (left positive); CameraShake := MovingSpeedXZ / 25, 0..1;
// - its driver (UncontrolledSlideDriver, 0x142f105a0): the floor's normal is taken while its y is under 0.99, else the last one stays; downhill D
//   lies in the slope, S across it (right, seen downhill): speed = min(max(0, velocity . D) + Gravity dt, MaxSlideSpeed), and the stick's left /
//   right goes along S at MaxStrafeSpeed. Crouched capsule, step-up on, not pushed by moving things (AvoidEncroachment 0);
// - ShouldExit (0x142f46730, with each of the driver's updates): from her place, DetectedExitRayLength out along the normal, a ray (0.1 m round)
//   the same length downhill: it hits something, or its end is in no slide volume;
// - the nodes UncontrolledSlideStart (by the yaw), UncontrolledSlide (nine poses over the yaw, the camera shake on top) and UncontrolledSlideEnd (by
//   her velocity's yaw and Ctrl; UncontrollableSlideEndDriver, a walking driver without the stick), their ways as below in their order; CurrentMove 17.
// The other nodes' ways in: Locomotion, CrouchWalk: EnterDelayed; Crouch, Slide Start (SlideOut), Slide, the rolls (SlideOut), the missed attacks:
// Enter; LandConduit's first way: Enter, not from a deadly height.
//
// And a floor she cannot stand on (CantStand on what is under her; Floor.IsUnstandable, asked by the walking drivers, 0x142f10f40): the stick does
// nothing there. She goes on the way she is moving (the way she faces when she is not) at her speed, at least 4 m/s, and is pulled down 2.455 m/s;
// no friction, no step-up. She can still jump off.
public sealed partial class CatalystFaithMode
{
	enum Slips { None, Start, Slide, End }
	Slips slip; FaithSequence slipSeq; float slipTick; string slipNote = "-";
	/// <summary>The kernel's Start.Timestamp and StartPosition, whether she is in a volume, ShouldExit, the normal the driver goes by.</summary>
	float slipSince; Vector3 slipFrom, slipNormal = Vector3.Up; bool slipIn, slipExit;
	/// <summary>Character.Velocity with its height (m/s): how far her last step really took her, against what carries her.</summary>
	Vector3 slipVelocity;
	/// <summary>The blend space's signal (CameraRelativeFloorNormalYaw, held to its change a tick), and the camera shake's weight and time.</summary>
	float slipYaw = float.NaN, shakeShown, shakeFrom, shakeTime, shakeFade = 1;

	string SlipNode => slip switch { Slips.Start => "UncontrolledSlideStart Node", Slips.Slide => "UncontrolledSlide Node", _ => "UncontrolledSlideEnd Node" };

	/// <summary>The volumes' part of the kernel, on her floor (null: none under her).</summary>
	void SlipKernel( Vector3 here, float? floor )
	{
		slipIn = floor is not null && PamUncontrollableSlideEntity.At( Scene, here );
		if ( !slipIn ) { slipSince = Time.Now; slipFrom = here; }
	}
	bool SlipEnter => slipIn && floorNormal.z is > 0 and < 0.98f && FaithDrivers.Slip is not null;
	bool SlipEnterDelayed => SlipEnter && (Time.Now - slipSince > 0.75f || slipFrom.Distance( WorldPosition ) > 2.5f * Metre);

	/// <summary>The slope's way across (right, seen downhill) and downhill.</summary>
	static (Vector3 Across, Vector3 Down) Slope( Vector3 n ) => (new Vector3( n.y, -n.x, 0 ).Normal, new Vector3( n.x * n.z, n.y * n.z, -(n.x * n.x + n.y * n.y) ).Normal);

	/// <summary>CameraRelativeFloorNormalYaw: the way downhill against her look, degrees, left positive.</summary>
	float DownhillYaw() => Wrap( YawOf( slipNormal ) - Controller.EyeAngles.yaw );

	/// <summary>Character.AngleOfVelocityRelativeYaw: her velocity against her look, degrees, right positive.</summary>
	float VelocityYaw() => velocity.WithZ( 0 ).Length > 1e-3f ? Wrap( Controller.EyeAngles.yaw - YawOf( velocity ) ) : 0;

	/// <summary>Into one of the nodes. The step goes on with <see cref="SlipStep"/>'s driver.</summary>
	void BeginSlip( Slips to, int blendTicks )
	{
		seq = null; seqSteers = false; missNode = null; pair = null; pairEnemy = null; pairDoor = null; rollArc = null; crouchJumpOn = null; seqOutBlend = -1; ducks = Ducks.None; slideToCrouchTick = -1; low = true;
		if ( slip is not (Slips.Start or Slips.Slide) ) slipNormal = floorNormal;
		slip = to; slipTick = 0; slipExit = false;
		slipSeq = to switch
		{
			Slips.Start => FaithPoses.Sequence( FaithPoses.Table( FaithPoses.SlipTables[0] )?.PickGame( n => n == "CameraRelativeFloorNormalYaw" ? DownhillYaw() : 0 ) ),
			Slips.End => FaithPoses.Sequence( FaithPoses.Table( FaithPoses.SlipTables[1] )?.PickGame( n => n == "Input.CrouchHold" ? held.Duck ? 1 : 0 : VelocityYaw() ) ),
			_ => null,
		};
		if ( to == Slips.Slide ) { slipYaw = float.NaN; shakeTime = 0; }
		currentMove = 17; Change( blendTicks ); shows = Shows.Slip; node = -1;
		slipNote = $"{to} {slipSeq?.Name} downhill {DownhillYaw():0} deg, velocity {VelocityYaw():0} deg";
	}

	/// <summary>Out of the slide; what she does next is up to the rest of the step (a jump, a fall, her crouch) or the pose (walking).</summary>
	Vector3? LeaveSlip( string to, int blendTicks )
	{
		slip = Slips.None; slipSeq = null; slipExit = false; slipNote = "left: " + to;
		if ( shows == Shows.Slip ) { Change( blendTicks ); shows = Shows.Stand; node = -1; }
		return null;
	}

	/// <summary>One step of the slide: the node's ways out in its order, then its driver. Null: out of it.</summary>
	Vector3? SlipStep( Vector3 here, Vector3 ahead, Vector3 right, Vector2 move, float? floor, float dt )
	{
		slipTick += dt * 60; bool atEnd = slipSeq is null || slipTick >= slipSeq.Ticks;
		bool Open( string window ) => slipSeq is not null && (slipSeq.Open( window, slipTick ) || slipSeq.Crossed( window, slipTick - dt * 60, slipTick ) || atEnd && slipSeq.Branches.Any( w => w.What == window ));
		if ( floor is null ) return LeaveSlip( "no floor", 20 );
		if ( slip == Slips.Start )
		{
			if ( slipExit ) BeginSlip( Slips.End, 8 );
			else if ( atEnd && SlipEnter ) BeginSlip( Slips.Slide, 15 );
			else if ( !slipIn && !CanStand() ) { ducks = Ducks.Crouch; low = true; return LeaveSlip( "crouch", 10 ); }
		}
		else if ( slip == Slips.Slide )
		{
			if ( slipExit ) BeginSlip( Slips.End, 8 );
			else if ( JumpPressed && MathF.Abs( DownhillYaw() ) <= 115 ) return LeaveSlip( "jump", 10 );   // CameraRelativeNormal.LookForward115Bool
		}
		else
		{
			if ( JumpPressed && MathF.Abs( VelocityYaw() ) <= 35 ) return LeaveSlip( "jump", 10 );   // Character.LookForward35Bool
			if ( held.Duck && Open( "CrouchOut" ) ) { ducks = Ducks.Crouch; low = true; return LeaveSlip( "crouch", 10 ); }
			if ( Open( "SlideOut" ) )
			{
				// SlideToCrouch IF AbortSlide (under 4 m/s), the Slide node itself (its entry Input.CrouchHold), SlideToCrouch IF !Input.CrouchHold
				low = true;
				if ( held.Duck && velocity.WithZ( 0 ).Length >= 4 ) { ducks = Ducks.Slide; slideTick = FaithPoses.Sequence( "CrouchSlideSeq" )?.Ticks ?? 0; uphill = 0; return LeaveSlip( "slide", 8 ); }
				ducks = Ducks.Crouch; slideToCrouchTick = 0; return LeaveSlip( "slide to crouch", 15 );
			}
			if ( Open( "EndBranch" ) ) return LeaveSlip( "walking", 8 );
		}
		if ( slip == Slips.End && FaithDrivers.SlipEnd is { } end )
		{
			velocity = WalkTicks( end, ahead, right, Vector3.Zero, 0, 0, dt );
			return velocity * Metre + Vector3.Down * floor.Value / dt;
		}
		return SlipDrive( here, move, floor.Value, dt );
	}

	/// <summary>The UncontrolledSlideDriver's step, and ShouldExit.</summary>
	Vector3 SlipDrive( Vector3 here, Vector2 move, float floor, float dt )
	{
		var d = FaithDrivers.Slip;
		if ( floorNormal.z < 0.99f ) slipNormal = floorNormal;
		var (across, down) = Slope( slipNormal );
		float speed = MathF.Min( MathF.Max( 0, Vector3.Dot( slipVelocity, down ) ) + d.Gravity * dt, d.MaxSlideSpeed );
		var v = across * -Math.Clamp( move.y, -1, 1 ) * d.MaxStrafeSpeed + down * speed;   // s&box's stick is left positive
		float reach = d.DetectedExitRayLength * Metre; var from = here + slipNormal * reach; var to = from + down * reach;
		var tr = Scene.Trace.Sphere( 0.1f * Metre, from, to ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water", "npc" ).Run();
		slipExit = tr.Hit || !PamUncontrollableSlideEntity.At( Scene, to );
		velocity = v.WithZ( 0 );
		return v * Metre + Vector3.Down * floor / dt;
	}

	/// <summary>The nodes' poses into the target.</summary>
	void SlipPose( float dt )
	{
		if ( slip != Slips.Slide || FaithPoses.Line( FaithPoses.SlipLines[0] ) is not { } line ) { if ( slipSeq is not null ) AddSequence( slipSeq, Shown( slipTick ), 1 ); return; }
		// the signal goes straight to its value, never round by 180 (IsWrapY 0), at most so much a tick
		float want = DownhillYaw(), ticks = dt * 60; slipYaw = float.IsNaN( slipYaw ) ? want : slipYaw + Math.Clamp( want - slipYaw, -line.XDec * ticks, line.XInc * ticks );
		var w = line.Weights( slipYaw );
		for ( int i = 0; i < w.Length; i++ ) if ( w[i] > 0 && FaithPoses.Sequence( line.Sequence[i] ) is { } q ) AddSequence( q, Shown( slipTick ) % MathF.Max( q.Ticks, 1 ), w[i] );
	}

	/// <summary>
	/// CameraShakeAdd over the UncontrolledSlide node's poses, by UncontrollableSlide.CameraShake, in and out with the node's blend. Its clip
	/// controller does not loop (the stand's additives have a looping one around them): it ends on its last frame (INFERRED).
	/// </summary>
	void ShakeStep( float dt )
	{
		if ( shows == Shows.Slip && slip == Slips.Slide ) { shakeShown = shakeFrom = Math.Clamp( velocity.WithZ( 0 ).Length / 25, 0, 1 ) * Math.Clamp( fade, 0, 1 ); shakeTime += dt; }
		else
		{
			// out with the blend that leaves the node; a later blend starts from what is left of it
			float f = Math.Clamp( fade, 0, 1 ); if ( f < shakeFade ) shakeFrom = shakeShown;
			shakeShown = shakeFrom * (1 - f); if ( f >= 1 ) shakeFrom = 0;
		}
		shakeFade = Math.Clamp( fade, 0, 1 );
	}

	// ---- floors she cannot stand on ----

	/// <summary>Floor.IsUnstandable, and whether this step was the walking drivers' own answer to it (no step-up, pulled down).</summary>
	bool floorSlips, slipsOff;

	/// <summary>The walking drivers' velocity on such a floor: the way she goes, or faces, at least 4 m/s.</summary>
	Vector3 SlipOff( Vector3 v, Vector3 ahead )
	{
		v = v.WithZ( 0 ); float speed = v.Length; slipsOff = true;
		return (speed > 1.5259e-5f ? v / speed : ahead.WithZ( 0 ).Normal) * MathF.Max( speed, 4 );
	}

	// ---- her trajectory's tilt ----

	// TrajectoryRotationTag, on Slide Start and Slide (1 s), UncontrolledSlideStart (0.3 s), UncontrolledSlide (0.1 s) and SlideTurn180 (not in the
	// mount): her whole trajectory - body and camera - turns from how it stood when the tag began to Floor.Normal, asked for again every tick, in
	// that time; without the tag back upright over the feature's DefaultTrajectoryRotationTimeToAlign (0.5 s).
	Vector3 bodyUp = Vector3.Up, bodyUpFrom = Vector3.Up, upPrev = Vector3.Up, upCur = Vector3.Up; float bodyUpTime = 99; string bodyUpNode;

	void TiltStep( float dt )
	{
		string at = null; float time = FaithPoses.TiltBack;
		if ( !airborne ) foreach ( var n in GameNodesNow() ) if ( FaithPoses.GameNode( n )?.Tilt is { } t ) { at = n; time = t; break; }
		if ( at != bodyUpNode ) { bodyUpNode = at; bodyUpFrom = bodyUp; bodyUpTime = 0; }
		bodyUpTime += dt; var to = Vector3.Up;
		if ( at is not null ) { float a = fixedCurTime > fixedPrevTime ? Math.Clamp( (Time.Now - fixedCurTime) / (fixedCurTime - fixedPrevTime), 0, 1 ) : 1; to = Vector3.Lerp( upPrev, upCur, a ).Normal; }
		float share = time > 0 ? Math.Clamp( bodyUpTime / time, 0, 1 ) : 1;
		bodyUp = share >= 1 ? to : Rotation.Slerp( Rotation.Identity, Rotation.FromToRotation( bodyUpFrom, to ), share ) * bodyUpFrom;
	}

	/// <summary>Her trajectory's rotation as shown: the tilt over her facing.</summary>
	Rotation ShownBody() { var yaw = Rotation.FromYaw( ShownBodyYaw() ); return bodyUp.z > 0.99999f ? yaw : Rotation.FromToRotation( Vector3.Up, bodyUp ) * yaw; }

	/// <summary>A pose for others, who are told her yaw only: the tilt put into the bones.</summary>
	Transform[] Tilted( Transform[] shown )
	{
		if ( bodyUp.z > 0.99999f ) return shown;
		var by = Rotation.FromYaw( lastShownYaw ).Inverse * Rotation.FromToRotation( Vector3.Up, bodyUp ) * Rotation.FromYaw( lastShownYaw );
		return shown.Select( t => new Transform( by * t.Position, by * t.Rotation ) ).ToArray();
	}
}
