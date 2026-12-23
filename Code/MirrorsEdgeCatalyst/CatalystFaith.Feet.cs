using System;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysM = System.Numerics.Matrix4x4;
using SysQ = System.Numerics.Quaternion;
using SysV = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith's feet: the game's footplant scene op ("Pamplona Faith Footplant SceneOp" {57030800}) and the third-person particle IK (PIK_3p), as
// our own code after what the game does (traced 2026-12-20; facts with their functions in C:\FrostbitePort\reference\faith_map\pik.md,
// "FOOTPLANT" / "WHO GETS WHICH IK"). Only her THIRD-PERSON body gets it (RigOpList3P_Faith; the first-person rig has no foot IK), and only
// while Character.EnableFootplanting is set: the Locomotion state-flow node's tag (standing, walking, running). Per foot, every frame:
// - planted in the animation: the clip's LeftFoot.vel < SpeedTolerance 0.1 and .height < FootHeightTolerance 0.14 (the toe: < 0.1 and
//   < ToeHeightTolerance 0.12) - the clips' foot-plant channels, blended like the pose (0x142f4d850 / 0x142f3e550);
// - the foot query (Faith's object +0xfd0, 0x143919d60; the joints from 0x142f43690's two transforms: record +0x160 foot, +0x164 toe): a
//   ray from 0.32 m over the TOE to 0.12 m under it; the hit plane (or a level one when the face is within 0.1736 of vertical) met by the
//   vertical line through the FOOT (ankle) gives the foot's plant point;
// - lock (0x142f43690): the foot when planted and the ray hit, the toe likewise; both: the one nearer its point (foot - its plant point,
//   toe - the hit). Targets (offsets from Faith's PamFootPlantEntityData, read by the query from its owner: ToeEffectorOffset 0.02,
//   FootEffectorOffset 0.08, the live values in the user's dump): the toe = the hit + 0.02 up; the foot = its plant point + 0.08 up, or
//   (the toe locked) the toe's target + (foot - toe);
// - the effector (0x142f457b0, BlendFrames 6): locked: the counter up 1 a tick to 6, the target held, position = lerp(animation, held,
//   counter / 6), weights 1; not locked: the counter down 2 a tick and the weight 0 at once (Faith's UseStepByStepSmoothing is off);
//   the foot's rotation is the animated one.
// - footplanting off (0x142f446b0): every effector unlocked.
// Stand-ins (GAPS.md): the held point while locked follows the target (the flag that would freeze it, rec +0x69, is not seen
// set); the game evaluates before the root moves and corrects by the trajectory delta (R7 / D8) - here the pose is the current one.
public sealed partial class CatalystFaithMode
{
	sealed class FootEffector { public SysV Held; public float Counter; }
	readonly FootEffector[] feet = { new(), new(), new(), new() };   // left foot, left toe, right foot, right toe
	ParticleIk feetIk; Transform[] modelFeet; int[] footBone;
	static readonly string[] FootBones = { "LeftFoot", "LeftToeBase", "RightFoot", "RightToeBase" };
	static readonly int[] FootSlots = { ParticleIk.SlotLeftFoot, 16, ParticleIk.SlotRightFoot, 17 };
	string feetNote = "-";
	const float ToeEffectorOffset = 0.02f, FootEffectorOffset = 0.08f;   // Faith's PamFootPlantEntityData

	(SysV Point, SysV Normal)? FootRay( SysV foot, SysV d )
	{
		var tr = Scene.Trace.Ray( G2W( foot - 0.32f * d ), G2W( foot + 0.12f * d ) ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		if ( !tr.Hit || tr.StartedSolid ) return null;
		return (W2G( tr.HitPosition ), SysV.Normalize( D2G( tr.Normal ) ));
	}

	/// <summary>One effector (0x142f457b0): its target position and weight this frame.</summary>
	(SysV Pos, float W) FootStep( FootEffector e, bool locked, SysV target, SysV anim, float ticks )
	{
		const float frames = 6;
		if ( !locked ) { e.Counter = Math.Clamp( e.Counter - 2 * ticks, 0, frames ); return (anim, 0); }
		e.Held = target; e.Counter = MathF.Min( frames, e.Counter + ticks );
		return (SysV.Lerp( anim, e.Held, e.Counter / frames ), 1);
	}

	/// <summary>
	/// The third-person pose: <see cref="model"/> (the animation) with the feet planted while footplanting is on; into <see cref="modelFeet"/>.
	/// </summary>
	void FeetIk( float dt )
	{
		var bonesN = FaithPoses.Bones; var parents = FaithPoses.Parents; if ( bonesN is null || model is null || locals is null ) return;
		if ( modelFeet is null || modelFeet.Length != model.Length ) modelFeet = new Transform[model.Length];
		Array.Copy( model, modelFeet, model.Length );
		if ( footBone is null ) footBone = Array.ConvertAll( FootBones, n => Array.IndexOf( bonesN, n ) );
		if ( Array.IndexOf( footBone, -1 ) >= 0 ) return;
		bool on = hang == Hangs.None && !airborne && (shows == Shows.Stand || shows == Shows.Loco);
		var root = Animated.WorldTransform; float ticks = dt * 60; var d = -SysV.UnitY;
		var eff = new ParticleIk.Effector[4]; bool any = false; feetNote = "";
		for ( int side = 0; side < 2; side++ )
		{
			int fi = side * 2, ti = side * 2 + 1;
			var fw = root.ToWorld( model[footBone[fi]] ); var tw = root.ToWorld( model[footBone[ti]] );
			var foot = W2G( fw.Position ); var toe = W2G( tw.Position );
			bool footPlanted = pose.Foot( side * 4 ) < 0.1f && pose.Foot( side * 4 + 1 ) < 0.14f;
			bool toePlanted = pose.Foot( side * 4 + 2 ) < 0.1f && pose.Foot( side * 4 + 3 ) < 0.12f;
			bool footLock = false, toeLock = false; SysV footT = foot, toeT = toe;
			if ( on && FootRay( toe, d ) is { } hit )
			{
				var pn = MathF.Abs( SysV.Dot( hit.Normal, d ) ) <= 0.1736f ? -d : hit.Normal;
				float den = SysV.Dot( pn, d ); var footPlant = MathF.Abs( den ) > 1e-6f ? foot + d * (SysV.Dot( pn, hit.Point - foot ) / den) : foot;
				footLock = footPlanted; toeLock = toePlanted;
				if ( footLock && toeLock ) { float dF = SysV.Distance( foot, footPlant ), dT = SysV.Distance( toe, hit.Point ); footLock = dF < dT; toeLock = dT <= dF; }
				toeT = hit.Point - ToeEffectorOffset * d;
				footT = toeLock ? toeT + (foot - toe) : footPlant - FootEffectorOffset * d;
			}
			var (tp, twt) = FootStep( feet[ti], toeLock, toeT, toe, ticks );
			var (fp, fwt) = FootStep( feet[fi], toeLock || footLock, footT, foot, ticks );
			foreach ( var (k, p, w, rot) in new[] { (fi, fp, fwt, fw.Rotation), (ti, tp, twt, tw.Rotation) } )
			{
				if ( w > 0 ) any = true;
				var lp = root.PointToLocal( G2W( p ) ); var lr = root.Rotation.Inverse * rot;
				eff[k] = new ParticleIk.Effector { Type = 1, Particle = FootSlots[k], Weight = w, F8 = w, Input = W2G( lp ), Orientation = R2G( lr ) };
			}
			feetNote += (side == 0 ? "L" : " R") + (footLock ? "F" : toeLock ? "T" : "-") + $"{feet[fi].Counter:0}/{feet[ti].Counter:0}";
		}
		if ( !any ) return;
		if ( feetIk is null || feetIk.Full[0] is null ) { feetIk = new ParticleIk(); feetIk.Setup( bonesN, parents ); }
		var poseG = feetIk.Pose.Length == bonesN.Length ? feetIk.Pose : new SysM[bonesN.Length];
		for ( int b = 0; b < bonesN.Length; b++ ) poseG[b] = SysM.CreateFromQuaternion( R2G( model[b].Rotation ) ) * SysM.CreateTranslation( W2G( model[b].Position ) );
		feetIk.Pose = poseG; feetIk.Effectors = eff; feetIk.Solve();
		for ( int b = 0; b < bonesN.Length; b++ )
		{
			var l = locals[b];
			if ( b < feetIk.LocalRotations.Length && feetIk.LocalRotations[b] is { } q ) l = l.WithRotation( G2R( q ) );
			if ( b == hipsBone && feetIk.HipsLocalPosition is { } h ) l = l.WithPosition( G2W( h ) );
			int up = parents[b]; modelFeet[b] = up >= 0 && up < b ? modelFeet[up].ToWorld( l ) : l;
		}
	}
}
