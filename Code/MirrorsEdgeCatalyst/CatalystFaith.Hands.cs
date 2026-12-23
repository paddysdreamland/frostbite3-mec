using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysM = System.Numerics.Matrix4x4;
using SysQ = System.Numerics.Quaternion;
using SysV = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith's hands on a ledge: the game's handplant scene op, hand-effector rig op and full-body IK, as our own code after what the game does
// (traced 2026-12-20 from the user's hanging dump; the facts with their functions are in C:\FrostbitePort\reference\faith_map\pik.md,
// "HANDPLANT RUNTIME FOUND" and after). Per hand, every frame:
// - enabled by Character.EnableHandIKLeft / Right, BoolGameStateTags in the hang sequences (the idles on their camera actors), read at the
//   sequence's shown tick;
// - the probe (0x14391a4a0, Faith's per-character probe; the plain-ledge path 0x14391a870 / 0x14391a100): her animated hand projected on the
//   ledge's edge line (the planes of the face, the top and the one through the hand across the edge), then a ray 2 cm under the edge through
//   the face (+-0.16 m) and one 2 cm inside the face down from 0.18 m over it: the contact is where face, top and hand planes meet; offsets
//   x -0.101 (fixed when the face is within 0.8264 of upright), y -0.02, a twist of -20 deg (both for the active ledge, not hanging free);
// - the handplant (0x142f3e720 / 0x142ef8250): a counter up 1 a tick to 12 while enabled, down 2 a tick when not; the contact sticks to the
//   ledge (taken anew below a counter of 6 within 0.24 m, or slid over 8 ticks to a hit 0.05..0.24 m away); the hand's frame from the
//   ledge normal n: X = (n x up) x n, Y = -n, Z = n x up, turned about X by the twist (minus for the right hand); the target = contact + x X'
//   + y Y'; reach = counter / 12;
// - the hand effector (0x142f04580): enabled: the hand moved toward the target by the reach (position lerp, rotation slerp), position and
//   orientation weights 1 (EnableHandplantOrientationEffector is always written 1), cached at full reach; not enabled: from the cache back
//   to the animated hand as the reach falls, then the cache follows the hand; pull / F10 weights are not written (the rig's defaults: 0);
// - the particle IK (Frostbite/ParticleIK.cs) on her model pose; its rotations (and hips place) replace the animation's.
// Stand-ins (GAPS.md): the active ledge (the game copies a ledge record into the character's +0xf40 +0x18 state by a step not found) is
// the hang's current ledge point and normal for both hands; hand IK only while hanging (the vaults', corners', pipes' tags are not used);
// hanging free (offsets -0.08 / -0.025, twist -25 / tilt -5) is not built; the probe's object paths (climb splines 0x14391a720, other
// objects 0x14391ac50) are not built; the counter's step is taken as ticks (its source at the job context's +100 is not read).
public sealed partial class CatalystFaithMode
{
	sealed class HandPlant
	{
		public SysV Contact, From, To, Position, CachePos;
		public SysQ Orientation = SysQ.Identity, CacheRot = SysQ.Identity;
		public float Counter, Slide;
	}

	readonly HandPlant[] plants = { new(), new() };
	ParticleIk handIk; Transform[] locals; int[] handBone; int hipsBone = -1;
	static readonly string[] HandIkStates = { "Character.EnableHandIKLeft", "Character.EnableHandIKRight" };
	string handNote = "-";

	// the game's frame (x her left, y up, z forward) in metres from s&box (x forward, y left, z up) in units, and back
	static SysV W2G( Vector3 v ) => new( v.y / Metre, v.z / Metre, v.x / Metre );
	static Vector3 G2W( SysV g ) => new Vector3( g.Z, g.X, g.Y ) * Metre;
	static SysV D2G( Vector3 d ) => new( d.y, d.z, d.x );
	static SysQ R2G( Rotation r ) => new( r.y, r.z, r.x, r.w );
	static Rotation G2R( SysQ q ) => new( q.Z, q.X, q.Y, q.W );
	static SysQ Ham( SysQ a, SysQ b ) => new(
		a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
		a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
		a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
		a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z );

	/// <summary>The game's quaternion blend: sign matched; a true slerp below cos 0.996195 (5 deg), else a normalised lerp.</summary>
	static SysQ GameSlerp( SysQ a, SysQ b, float t )
	{
		float c = SysQ.Dot( a, b ); if ( c < 0 ) { a = -a; c = -c; }
		float wa = 1 - t, wb = t;
		if ( c <= 0.996195f ) { float th = MathF.Acos( Math.Clamp( c, -1, 1 ) ), s = MathF.Sin( th ); wa = MathF.Sin( (1 - t) * th ) / s; wb = MathF.Sin( t * th ) / s; }
		var r = new SysQ( a.X * wa + b.X * wb, a.Y * wa + b.Y * wb, a.Z * wa + b.Z * wb, a.W * wa + b.W * wb );
		return c <= 0.996195f ? r : SysQ.Normalize( r );
	}

	/// <summary>Three planes n . x = d meeting in one point (0x142a68850); null when they do not.</summary>
	static SysV? Planes( SysV n1, float d1, SysV n2, float d2, SysV n3, float d3 )
	{
		var c23 = SysV.Cross( n2, n3 ); float det = SysV.Dot( n1, c23 ); if ( MathF.Abs( det ) < 1e-8f ) return null;
		return (d1 * c23 + d2 * SysV.Cross( n3, n1 ) + d3 * SysV.Cross( n1, n2 )) / det;
	}

	(SysV Point, SysV Normal)? HandRay( SysV a, SysV b )
	{
		var tr = Scene.Trace.Ray( G2W( a ), G2W( b ) ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		if ( !tr.Hit || tr.StartedSolid || !(tr.Fraction > 0) ) return null;
		return (W2G( tr.HitPosition ), SysV.Normalize( D2G( tr.Normal ) ));
	}

	/// <summary>
	/// The plain-ledge probe (0x14391a870 / 0x14391a100): p, n = the active ledge's point and normal; the hand's projection on the edge line,
	/// refined by the face ray and the top ray. Fixed = the face is within 0.8264 of upright (struct +0xe0: the fixed x offset is used).
	/// </summary>
	(SysV Point, SysV Normal, bool Fixed) HandProbe( SysV p, SysV n, SysV hand )
	{
		var up = SysV.UnitY;
		if ( !(MathF.Abs( SysV.Dot( n, up ) ) < 0.8264f) ) return (p, n, false);
		var e = SysV.Cross( n, up ); float de = SysV.Dot( e, hand );
		var c0 = Planes( n, SysV.Dot( n, p ), up, SysV.Dot( up, p ), e, de ) ?? p;
		var contact = c0; var nf = n;
		if ( HandRay( c0 + 0.16f * n - 0.02f * up, c0 - 0.16f * n - 0.02f * up ) is { } r1 )
		{
			nf = r1.Normal;
			if ( HandRay( r1.Point - 0.02f * nf + 0.18f * up, r1.Point - 0.02f * nf - 0.18f * up ) is { } r2 )
				contact = MathF.Abs( SysV.Dot( nf, r2.Normal ) ) >= 0.8264f ? (r2.Point + r1.Point) * 0.5f
					: Planes( nf, SysV.Dot( nf, r1.Point ), r2.Normal, SysV.Dot( r2.Normal, r2.Point ), e, de ) ?? contact;
		}
		return (contact, nf, true);
	}

	/// <summary>One hand's handplant (0x142f3e720 / 0x142ef8250): counter, sticky contact, frame, target. False when it found no ledge.</summary>
	bool HandPlantStep( int side, bool enabled, SysV hand, float ticks )
	{
		var pl = plants[side];
		if ( enabled && hangN.Length > 1e-4f )
		{
			var (hit, nf, fixedX) = HandProbe( W2G( hangL ), SysV.Normalize( D2G( hangN.WithZ( 0 ).Normal ) ), hand );
			if ( nf.LengthSquared() > 1e-8f )
			{
				// the contact (the active ledge: Character.IKUseActiveLedge, kernel 9b6a0800, while hanging)
				float d = SysV.Distance( hit, pl.Contact ); bool slide = d > 0.05f && d <= 0.24f;
				if ( pl.Counter <= 0 || (pl.Counter < 6 && d <= 0.24f) ) { pl.Contact = hit; pl.Slide = 0; }
				else if ( pl.Slide <= 0 ) { if ( slide ) { pl.From = pl.Contact; pl.To = hit; pl.Slide = ticks; } }
				else { pl.Slide = Math.Clamp( pl.Slide + ticks, 0, 8 ); pl.Contact = SysV.Lerp( pl.From, pl.To, pl.Slide / 8 ); if ( pl.Slide >= 7.99998f ) pl.Slide = 0; }
				// the frame from the normal, the twist (struct +0xd0 = -20 deg, the right hand's negated) and the offsets
				var up = SysV.UnitY; var A = SysV.Normalize( SysV.Cross( nf, up ) ); var X = SysV.Cross( A, nf );
				var frame = SysQ.CreateFromRotationMatrix( new SysM( X.X, X.Y, X.Z, 0, -nf.X, -nf.Y, -nf.Z, 0, A.X, A.Y, A.Z, 0, 0, 0, 0, 1 ) );
				var q = SysQ.Normalize( Ham( frame, SysQ.CreateFromAxisAngle( SysV.UnitX, -20f * (side == 0 ? 1 : -1) * MathF.PI / 180 ) ) );
				var R = SysM.CreateFromQuaternion( q ); var Xq = new SysV( R.M11, R.M12, R.M13 ); var Yq = new SysV( R.M21, R.M22, R.M23 );
				float x = fixedX ? -0.101f : SysV.Dot( hand - pl.Contact, Xq );
				pl.Orientation = q; pl.Position = pl.Contact + Xq * x + Yq * -0.02f;
				pl.Counter = MathF.Min( 12, pl.Counter + ticks );
				return true;
			}
		}
		pl.Counter = Math.Clamp( pl.Counter - 2 * ticks, 0, 12 );
		return false;
	}

	/// <summary>One hand's effector (0x142f04580): the IK target and its position / orientation weights.</summary>
	(SysV Pos, SysQ Rot, float W, float F8) HandEffector( int side, bool enabled, SysV handPos, SysQ handRot )
	{
		var pl = plants[side]; float reach = pl.Counter / 12;
		if ( !enabled )
		{
			if ( reach >= 1.52588e-5f ) return (SysV.Lerp( handPos, pl.CachePos, reach ), GameSlerp( handRot, pl.CacheRot, reach ), 1, 1);
			pl.CachePos = handPos; pl.CacheRot = handRot; return (handPos, handRot, 0, 0);
		}
		var pos = SysV.Lerp( handPos, pl.Position, reach ); var rot = GameSlerp( handRot, pl.Orientation, reach );
		if ( reach >= 0.999985f ) { pl.CachePos = pos; pl.CacheRot = rot; }
		return (pos, rot, 1, 1);
	}

	/// <summary>
	/// After the animated pose (locals and model): the two hands' handplant and effectors, and when either has weight the particle IK on her
	/// model pose (her renderer's local space in the game's frame and metres); its rotations and hips place replace the animation's.
	/// </summary>
	void HandsIk( float dt )
	{
		var bonesN = FaithPoses.Bones; var parents = FaithPoses.Parents; if ( bonesN is null || model is null || locals is null ) return;
		if ( handBone is null ) { handBone = new[] { Array.IndexOf( bonesN, "LeftHand" ), Array.IndexOf( bonesN, "RightHand" ) }; hipsBone = Array.IndexOf( bonesN, "Hips" ); }
		if ( handBone[0] < 0 || handBone[1] < 0 ) return;
		var root = Animated.WorldTransform; float ticks = dt * 60;
		var shown = hang != Hangs.None ? hangSeq : null; float tick = shown is not null ? HangShownTick() : 0;
		var eff = new ParticleIk.Effector[2]; bool any = false; handNote = "";
		for ( int s = 0; s < 2; s++ )
		{
			var hw = root.ToWorld( model[handBone[s]] ); var hp = W2G( hw.Position ); var hr = R2G( hw.Rotation );
			bool en = shown is not null && shown.StateOn( HandIkStates[s], tick );
			en = HandPlantStep( s, en, hp, ticks ) && en;
			var (pos, rot, w, f8) = HandEffector( s, en, hp, hr );
			if ( w > 0 ) any = true;
			var lp = root.PointToLocal( G2W( pos ) ); var lr = root.Rotation.Inverse * G2R( rot );
			eff[s] = new ParticleIk.Effector { Type = 1, Particle = s == 0 ? ParticleIk.SlotLeftHand : ParticleIk.SlotRightHand, Weight = w, F8 = f8, Input = W2G( lp ), Orientation = R2G( lr ) };
			handNote += (s == 0 ? "L" : " R") + (en ? "+" : "-") + $"{plants[s].Counter:0}";
		}
		if ( !any ) return;
		if ( handIk is null || handIk.Full[0] is null ) { handIk = new ParticleIk(); handIk.Setup( bonesN, parents ); }
		var poseG = handIk.Pose.Length == bonesN.Length ? handIk.Pose : new SysM[bonesN.Length];
		for ( int b = 0; b < bonesN.Length; b++ ) poseG[b] = SysM.CreateFromQuaternion( R2G( model[b].Rotation ) ) * SysM.CreateTranslation( W2G( model[b].Position ) );
		handIk.Pose = poseG; handIk.Effectors = eff; handIk.Solve();
		for ( int b = 0; b < bonesN.Length; b++ )
		{
			var l = locals[b];
			if ( b < handIk.LocalRotations.Length && handIk.LocalRotations[b] is { } q ) l = l.WithRotation( G2R( q ) );
			if ( b == hipsBone && handIk.HipsLocalPosition is { } h ) l = l.WithPosition( G2W( h ) );
			int up = parents[b]; model[b] = up >= 0 && up < b ? model[up].ToWorld( l ) : l;
		}
	}
}
