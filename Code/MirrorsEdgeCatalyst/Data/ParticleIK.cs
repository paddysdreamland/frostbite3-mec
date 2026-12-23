using System;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

// Inside the namespace on purpose (as FaithDrivers.cs / MotionClips.cs): the s&box vectors must not win here.
using System.Numerics;
using Frostbite3.Formats;

// The game's full-body particle IK (ANT rig op "ParticleIK": "PIK Rigop" in RigOpList1P, "PIK_3p" in RigOpList3P_Faith). Our own code,
// written after the solver's behaviour as traced from the user's dump (its steps, order, rules and constants; the facts with the functions
// they come from are in C:\FrostbitePort\reference\faith_map\pik.md). Pure maths on model-space poses (System.Numerics), so it can be
// tested outside s&box (C:\FrostbitePort\tools\pik). Faith's ParticleIKFeatureAsset {e16e0800} maps 24 slots to her joints; the solver works on two particle
// sets: the FULL set (the 24 slots, slot order) and the PASS-A set (14 particles: hips, legs, a virtual chest, arms; table 0x141ab2230).
// State (2026-12-20): the whole solve; only the flag-2 feet walk (0x142f570c0 path) is left out. Inputs: Pose (model space) + Effectors; outputs: LocalRotations + HipsLocalPosition.
// Lengths the decompiler showed as squared sums are true lengths where the code has a sqrtps (checked case by case in pik.md).
public sealed class ParticleIk
{
	/// <summary>A particle (the game's 0xb0 record): its parent, joint type, effector, rest length to the parent, place, solved rotation.</summary>
	public sealed class Particle
	{
		public int Index, Parent = -1, Type, Joint = -1, Effector = -1, Limit = -1, RefPoint = -1;
		public float Length;
		public Vector3 Pos; public bool PosSet;
		public Quaternion Rot = Quaternion.Identity; public bool RotSet;
		public Quaternion Acc = Quaternion.Identity; public int AccCount;
		public int Children;
	}

	/// <summary>An effector (the game's 0x60 record), fed from the rig's DOFs (0x142f50090).</summary>
	public sealed class Effector
	{
		/// <summary>0 = hips / root (pass A), 10 / 15 = special (15: an aim, 0x142f57ff0), others = a joint target.</summary>
		public int Type, Particle = -1;
		/// <summary>DOF floats: +0x8, +0xc (the position weight), +0x10, +0x14 (the pull / reach weight).</summary>
		public float F8, Weight, F10, Pull;
		public Quaternion Orientation = Quaternion.Identity;
		/// <summary>+0x30: the input target; +0x40: the weighted target the passes use (0x142f54d50).</summary>
		public Vector3 Input, Target; public bool Active;
	}

	/// <summary>A knee / elbow's pole record (0x50): two auxiliary points 0.15 m either side of the joint and their lengths (0x142f552c0).</summary>
	public sealed class Pole
	{
		public bool Has0, Has1, Flipped;
		public Vector3 P0, P1;
		/// <summary>Per side k: to the end joint (+0x38 + 0xc k), to the mid (+0x34 + 0xc k), to the root ((k + 4) * 0xc).</summary>
		public float[] ToEnd = new float[2], ToMid = new float[2], ToRoot = new float[2];
	}

	// ---- Faith's rig (ParticleIKFeatureAsset {e16e0800}) ----

	/// <summary>The 24 slots, by joint name (MappedJoints of Faith's feature, names from her skeleton).</summary>
	public static readonly string[] Slots =
	{
		"AITrajectory", "Hips", "LeftUpLeg", "LeftLeg", "LeftFoot", "RightUpLeg", "RightLeg", "RightFoot", "Spine",
		"LeftArm", "LeftForeArm", "LeftHand", "RightArm", "RightForeArm", "RightHand", "Head", "LeftToeBase", "RightToeBase",
		"LeftShoulder", "RightShoulder", "Neck", "Spine1", "Spine2", "Neck1",
	};
	public const int SlotHips = 1, SlotLeftUpLeg = 2, SlotLeftFoot = 4, SlotRightUpLeg = 5, SlotRightFoot = 7, SlotSpine = 8, SlotLeftArm = 9,
		SlotLeftHand = 11, SlotRightArm = 12, SlotRightHand = 14, SlotHead = 15, SlotLeftShoulder = 18, SlotRightShoulder = 19, SlotNeck = 20,
		SlotSpine2 = 22;

	/// <summary>Joint type -> body part (table 0x142101900): 0 spine / head, 1 left arm, 2 right arm, 3 left leg, 4 right leg, 5 root.</summary>
	static readonly int[] PartOfType = { 5, 5, 3, 3, 3, 4, 4, 4, 0, 1, 1, 1, 2, 2, 2, 0, 3, 4, 1, 2, 0, 0, 0, 0, 5 };

	/// <summary>The chest tetrahedron's four slots (table 0x142101704): Spine2, LeftShoulder, RightShoulder, Neck; and its six pairs (0x142101724).</summary>
	static readonly int[] ChestSlots = { SlotSpine2, SlotLeftShoulder, SlotRightShoulder, SlotNeck };
	static readonly (int A, int B)[] ChestPairs = { (0, 1), (0, 2), (0, 3), (3, 1), (3, 2), (1, 2) };

	/// <summary>Pass B's chains (start slot, end slot): hands (0x142101670), feet (0x142101688), head (0x142101c08), spine (0x142101c20).</summary>
	static readonly (int Start, int End)[] HandChains = { (SlotLeftHand, SlotLeftShoulder), (SlotRightHand, SlotRightShoulder) };
	static readonly (int Start, int End)[] FootChains = { (16, SlotLeftUpLeg), (17, SlotRightUpLeg) };
	static readonly (int Start, int End) HeadChain = (SlotHead, SlotNeck), SpineChain = (SlotSpine2, SlotSpine);

	/// <summary>The pass-A body (table 0x141ab2230): (parent, slot); slot 24 = the virtual chest between LeftArm and RightArm.</summary>
	static readonly (int Parent, int Slot)[] PassA =
	{
		(-1, SlotHips), (0, 2), (1, 3), (2, 4), (0, 5), (4, 6), (5, 7), (0, 24), (7, 9), (8, 10), (9, 11), (7, 12), (11, 13), (12, 14),
	};

	/// <summary>Iterations: pass A 4, pass B 8 (the job's defaults, 0x142f50a90).</summary>
	public int PassAIterations = 4, PassBIterations = 8;

	public readonly Particle[] Full = new Particle[24];
	public readonly Particle[] A = new Particle[14];
	public readonly Pole[] Poles = new Pole[4];          // knees / elbows of the 4 limbs (feet 4 / 7, hands 11 / 14)
	public Effector[] Effectors = Array.Empty<Effector>();

	/// <summary>The rig's pose, model space, one per skeleton joint (set before each solve).</summary>
	public Matrix4x4[] Pose = Array.Empty<Matrix4x4>();
	public int[] SlotJoint = new int[24];

	// rest distances: the chest tetrahedron's six (+0x98..), shoulder width (+0xa4), hip width (+0xa8)
	readonly float[] chestRest = new float[6]; float shoulderRest, hipRest;
	// pass-A limb reach / span (+0x84 / +0x8c / +0x94 by limb)
	readonly float[] reach = new float[14], span = new float[14];

	/// <summary>The rig's parents (skeleton joint -> parent joint), for the write-back.</summary>
	public int[] RigParents = Array.Empty<int>();

	/// <summary>
	/// The full set's structure from her skeleton: each slot's joint, and its parent = the nearest mapped ancestor (the joint records' parents;
	/// for Faith every slot's rig parent chain reaches the slot the game lists, her roll joints being siblings, not links).
	/// </summary>
	public void Setup( string[] bones, int[] parents )
	{
		RigParents = parents;
		for ( int s = 0; s < 24; s++ ) SlotJoint[s] = Array.IndexOf( bones, Slots[s] );
		for ( int s = 0; s < 24; s++ )
		{
			int j = SlotJoint[s], p = j >= 0 ? parents[j] : -1, ps = -1;
			while ( p >= 0 && ps < 0 ) { ps = Array.IndexOf( SlotJoint, p ); if ( ps < 0 ) p = parents[p]; }
			Full[s] = new Particle { Index = s, Parent = ps, Type = s, Joint = j };
		}
		int[] ends = { SlotLeftFoot, SlotRightFoot, SlotLeftHand, SlotRightHand };
		for ( int i = 0; i < 4; i++ ) { Poles[i] = new Pole(); Full[ends[i]].Limit = i; }
	}

	/// <summary>
	/// Per solve, from the current pose (the game recomputes these every run, 0x142f54df0 / 0x142f55020 from the animated pose's model
	/// transforms): places, rest lengths, the chest tetrahedron's six distances, the knee / elbow poles; solved rotations and accumulators reset.
	/// </summary>
	void Prepare()
	{
		foreach ( var p in Full ) { p.Pos = PosePos( p.Index ); p.PosSet = true; p.RotSet = false; p.Acc = Quaternion.Identity; p.AccCount = 0; p.Children = 0; }
		foreach ( var p in Full ) p.Length = p.Parent >= 0 ? Vector3.Distance( p.Pos, Full[p.Parent].Pos ) : 0;
		for ( int i = 0; i < 6; i++ ) chestRest[i] = Vector3.Distance( Full[ChestSlots[ChestPairs[i].A]].Pos, Full[ChestSlots[ChestPairs[i].B]].Pos );
		int[] ends = { SlotLeftFoot, SlotRightFoot, SlotLeftHand, SlotRightHand };
		foreach ( int e in ends ) { MakePole( e, 0 ); MakePole( e, 1 ); }
	}

	// ---- effectors (0x142f54d50) ----

	bool Live( int e ) => e >= 0 && e < Effectors.Length && Effectors[e].Weight > 0 && Effectors[e].Pull > 0;

	/// <summary>0x142f54d50: each effector with weight > 0 on a particle: its working target = the particle's pose + (input - pose) * weight.</summary>
	void WeighEffectors()
	{
		foreach ( var p in Full ) p.Effector = -1;
		for ( int i = 0; i < Effectors.Length; i++ )
		{
			var e = Effectors[i]; e.Active = false;
			if ( e.Particle < 0 || e.Particle >= 24 ) continue;
			Full[e.Particle].Effector = i;
			if ( !(e.Weight > 0) ) continue;
			var pose = PosePos( e.Particle ); e.Target = pose + (e.Input - pose) * e.Weight; e.Active = true;
		}
	}

	/// <summary>
	/// 0x142f56650: for every effector on a particle (skipped when the particle's +8 is 2; not one of Faith's slots' joints), that particle
	/// and its ancestors up to (not including) the first one with an effector of its own count one more (+0x94).
	/// </summary>
	void CountBelow()
	{
		for ( int i = 0; i < Effectors.Length; i++ )
		{
			int p = Effectors[i].Particle; if ( p < 0 || p >= 24 ) continue;
			for ( int guard = 0; p >= 0 && guard < 24; guard++ )
			{
				Full[p].Children++;
				int par = Full[p].Parent; if ( par < 0 || Full[par].Effector >= 0 ) break;
				p = par;
			}
		}
	}

	// ---- pass A (the 14-particle body) ----

	Vector3 pullA, pullB; float stretch; Vector3 chestStart;

	/// <summary>The solver's flags (+0xb8): 0x800 = leave the head out of the spine's turn (0x142f54100). Source not traced (0 here).</summary>
	public int Flags;

	/// <summary>
	/// The chest's solved rotation for the write-back (solver +0x10) and the shoulder-axis turn (+0x20, valid when <see cref="ChestTurned"/>):
	/// set by the transfer (0x142f53860 / 0x142f54100).
	/// </summary>
	public Quaternion ChestRotation = Quaternion.Identity, ShoulderTurn; public bool ChestTurned;

	/// <summary>
	/// 0x142f566e0: the pass-A body from the pose: each particle at its slot's place (the chest 7 between LeftArm and RightArm), moved by w *
	/// (input - hips) when the hips' effector has weight w; effector indices from the full particles; rest lengths, limb reach (end + mid
	/// lengths) and span (root - end now) for hands 10 / 13 and feet 3 / 6.
	/// </summary>
	void BuildPassA()
	{
		var offset = Vector3.Zero;
		if ( Full[SlotHips].Effector is var he && he >= 0 && Effectors[he].Weight > 0 ) offset = (Effectors[he].Input - PosePos( SlotHips )) * Effectors[he].Weight;
		for ( int i = 0; i < 14; i++ )
		{
			var (parent, slot) = PassA[i];
			A[i] ??= new Particle();
			var p = A[i]; p.Index = i; p.Parent = parent; p.Type = slot; p.RotSet = false;
			p.Pos = (slot == 24 ? (PosePos( SlotLeftArm ) + PosePos( SlotRightArm )) * 0.5f : PosePos( slot )) + offset; p.PosSet = true;
			p.Effector = slot < 24 ? Full[slot].Effector : -1;
		}
		for ( int i = 1; i < 14; i++ ) A[i].Length = Vector3.Distance( A[i].Pos, A[A[i].Parent].Pos );
		// reach = the full end's + mid's rest lengths, span = |full grandparent - full end| now (by the limb's slot)
		foreach ( int end in new[] { 10, 13, 3, 6 } )
		{
			int slot = A[end].Type, mid = Full[slot].Parent, root = mid >= 0 ? Full[mid].Parent : -1; if ( root < 0 ) continue;
			reach[end] = Full[slot].Length + Full[mid].Length; span[end] = Vector3.Distance( Full[root].Pos, Full[slot].Pos );
		}
		// the chest's start (solver +0x40) and the widths from these places (+0xa4 shoulders 8 / 11, +0xa8 hips 1 / 4)
		chestStart = A[7].Pos;
		shoulderRest = Vector3.Distance( A[8].Pos, A[11].Pos ); hipRest = Vector3.Distance( A[1].Pos, A[4].Pos );
	}

	/// <summary>One pass-A round (0x142f58b70).</summary>
	void PassAStep()
	{
		stretch = 0; pullA = Vector3.Zero; pullB = Vector3.Zero;
		bool shoulder = false;
		// the arms: a shoulder effector drags the arm (0x142f58de0), else the hand reaches (0x142f59350)
		if ( Live( A[8].Effector ) ) { ShoulderPull( 10 ); shoulder = true; } else if ( Live( A[10].Effector ) ) HandReach( 10 );
		if ( Live( A[11].Effector ) ) { ShoulderPull( 13 ); shoulder = true; } else if ( Live( A[13].Effector ) ) HandReach( 13 );
		// the legs (0x142f58ea0), then the pelvis between them (0x142f596f0)
		var hipL0 = A[1].Pos; var hipR0 = A[4].Pos;
		if ( Live( A[3].Effector ) ) Leg( 3 );
		if ( Live( A[6].Effector ) ) Leg( 6 );
		Pelvis( hipL0, hipR0 );
		if ( shoulder ) A[0].Pos += 0.5f * 0.9f * pullA;
		Shoulders();
		var hips0 = A[0].Pos; var chest0 = A[7].Pos;
		float sUp = 1, sDown = 1;
		Squash( pullA, 0.5f, 1.5f, ref sUp, ref sDown );
		Squash( pullB, 0, 1.5f, ref sUp, ref sDown );
		Spine( sUp, sDown );
		var d0 = A[0].Pos - hips0; A[1].Pos += d0; A[4].Pos += d0;
		var d7 = A[7].Pos - chest0; A[8].Pos += d7; A[11].Pos += d7;
	}

	/// <summary>0x142f58de0: the shoulder's effector: the whole arm moved so the shoulder lands on its target; the pull += move * its +0x14.</summary>
	void ShoulderPull( int end )
	{
		int mid = A[end].Parent, root = A[mid].Parent; var e = Effectors[A[root].Effector];
		var d = e.Target - A[root].Pos;
		A[end].Pos += d; A[mid].Pos += d; A[root].Pos = e.Target;
		stretch = 1; pullA += d * e.Pull;
	}

	/// <summary>
	/// 0x142f59350: a hand toward its target T from the shoulder R. Within 0.999 of the reach: only when the elbow has an effector whose +0x10 = w
	/// makes c w > d (c = |R - E| now, d = |T - R|) the shoulder steps back to keep the span c k (k = clamp((1.875 - 0.625 w) w)) and the arm is
	/// solved (two-bone); out of reach: the arm straightened at T, the stretch kept. The shoulder's move goes to the pull.
	/// </summary>
	void HandReach( int end )
	{
		int mid = A[end].Parent, root = A[mid].Parent; var T = Effectors[A[end].Effector].Target;
		var R = A[root].Pos; float d = Vector3.Distance( T, R ), max = reach[end];
		if ( d <= max * 0.999f )
		{
			float c = Vector3.Distance( R, A[end].Pos );
			float w = A[mid].Effector >= 0 ? Effectors[A[mid].Effector].F10 : -1;
			if ( c * w <= d ) return;
			float k = Math.Clamp( (1.875f - 0.625f * w) * w, 0, 1 );
			var R2 = R - (c * k - d) * Dir( T - R );
			TwoBone( A, T, R2, end );
			pullA += R2 - R;
		}
		else
		{
			var dir = Dir( T - R ); var M = T - A[end].Length * dir; var R2 = M - A[mid].Length * dir;
			A[end].Pos = T; A[mid].Pos = M; A[root].Pos = R2;
			stretch = MathF.Max( stretch, Math.Clamp( (d / max - 0.999f) * 20, 0, 1 ) );
			pullA += R2 - R;
		}
	}

	/// <summary>
	/// 0x142f58ea0 / 0x142f59120: a foot toward its target from the hip. If the foot must reach further (|E - R| < 0.999 |T - R|): the hip moves
	/// toward T by (0.999 - |E-R|/|T-R|) * s (s = the knee effector's +0x10 clamped), the knee by two-bone (on the line when out of reach), the
	/// foot on T; the stretch kept (x 10). Else, with a knee effector and c w > d, the hip steps back and the leg is solved (two-bone).
	/// </summary>
	void Leg( int end )
	{
		int mid = A[end].Parent, root = A[mid].Parent; var T = Effectors[A[end].Effector].Target;
		var R = A[root].Pos; float w = A[mid].Effector >= 0 ? Effectors[A[mid].Effector].F10 : 0;
		float dT = Vector3.Distance( T, R ), dC = Vector3.Distance( A[end].Pos, R );
		float L1 = A[mid].Length, L2 = A[end].Length;
		if ( dC < dT * 0.999f )
		{
			float k = 0.999f - dC / dT, s = Math.Clamp( (w - 1.52588e-5f) / 0.999969f, 0, 1 );
			var hip = R + (T - R) * k * s;
			if ( !TwoBoneMid( T, hip, A[mid].Pos - R, A[end].Pos - R, L1, L2, out var knee ) && dT >= L1 + L2 - 1.52588e-5f ) knee = R + (T - R) * (1 - L2 / dT);
			A[end].Pos = T; A[mid].Pos = knee; A[root].Pos = hip;
			pullB += hip - R;
			stretch = MathF.Max( stretch, Math.Clamp( k * 10, 0, 1 ) );
		}
		else if ( A[mid].Effector >= 0 && dC * w > dT )
		{
			var R2 = R - (dC * w - dT) * Dir( T - R );
			TwoBone( A, T, R2, end );
			pullB += R2 - R;
		}
	}

	/// <summary>
	/// 0x142f596f0: the pelvis after the legs: both hips pulled toward their old place + 0.9 * (the sum of their moves) (blend 0.9), the
	/// chest-side particles 8 / 11 by half that sum, the hip width restored (half each), the hips particle turned by the shortest arc from the
	/// old hip axis to the new about their midpoint.
	/// </summary>
	void Pelvis( Vector3 hipL0, Vector3 hipR0 )
	{
		var a0 = Dir( hipL0 - hipR0 ); var o = A[0].Pos - (hipL0 + (hipR0 - hipL0) * 0.5f);
		var D = ((A[4].Pos - hipR0) + (A[1].Pos - hipL0)) * 0.9f;
		A[1].Pos += ((D + hipL0) - A[1].Pos) * 0.9f; A[4].Pos += ((D + hipR0) - A[4].Pos) * 0.9f;
		A[8].Pos += D * 0.5f; A[11].Pos += D * 0.5f;
		var across = A[4].Pos - A[1].Pos; float k = (1 - (hipRest + 1e-6f) / (across.Length() + 1e-6f)) * 0.5f;
		A[1].Pos += across * k; A[4].Pos -= across * k;
		var q = ShortestArc( a0, Dir( A[1].Pos - A[4].Pos ) );
		A[0].Pos = Vector3.Transform( o, q ) + (A[1].Pos + (A[4].Pos - A[1].Pos) * 0.5f);
	}

	/// <summary>0x142f59a20: the shoulders 8 / 11 back to their rest distance (half each), the chest 7 between them.</summary>
	void Shoulders()
	{
		var d = A[11].Pos - A[8].Pos; float k = (1 - (shoulderRest + 1e-6f) / (d.Length() + 1e-6f)) * 0.5f;
		A[8].Pos += d * k; A[11].Pos -= d * k; A[7].Pos = A[8].Pos + (A[11].Pos - A[8].Pos) * 0.5f;
	}

	/// <summary>0x142f51040: factors from a pull's vertical against horizontal share (y up: (up, down), else swapped; eased between 0.75 and 1.5).</summary>
	static void Squash( Vector3 pull, float up, float down, ref float sUp, ref float sDown )
	{
		float y = MathF.Abs( pull.Y ), h = MathF.Sqrt( pull.X * pull.X + pull.Z * pull.Z ); if ( y <= 1.52588e-5f ) return;
		float f1 = up, f2 = down; if ( pull.Y < 0 ) (f1, f2) = (down, up);
		if ( h <= 1.52588e-5f || h * 1.5f <= y || y <= h * 0.75f ) { if ( y <= h * 0.75f ) { f1 = 1; f2 = 1; } }
		else { float t = (y / h - 0.75f) / 0.75f; f1 = (f1 - 1) * t + 1; f2 = (f2 - 1) * t + 1; }
		sUp *= f1; sDown *= f2;
	}

	/// <summary>
	/// 0x142f5a700(7, 0.5): the chest - hips link back to its length, half each: the chest along the link; the hips' move scaled vertically by
	/// sUp and horizontally by sqrt((3 - s^2)/2) (s = sUp when that move goes up, else sDown; the disassembly at 0x142f5a7c7).
	/// </summary>
	void Spine( float sUp, float sDown )
	{
		var C = A[7]; var P = A[0]; var d = P.Pos - C.Pos;
		float c = 1 - (C.Length + 1e-6f) / (d.Length() + 1e-6f);
		var half = d * (0.5f * c);
		float s = half.Y > 0 ? sUp : sDown; float f = 3 - s * s >= 0 ? MathF.Sqrt( (3 - s * s) * 0.5f ) : 0;
		C.Pos += half;
		P.Pos -= new Vector3( half.X * f, half.Y * sUp, half.Z * f );
	}

	// ---- the solve (job 0x142f50a90 -> 0x142f50960, 0x142f51190, 0x142f52390) ----

	/// <summary>The write-back: local rotations by skeleton joint (null = untouched) and the hips' local position (null = untouched).</summary>
	public Quaternion?[] LocalRotations = Array.Empty<Quaternion?>();
	public Vector3? HipsLocalPosition;

	/// <summary>
	/// One run: <see cref="Pose"/> (model space, by skeleton joint) and <see cref="Effectors"/> set by the caller. Prepare from the pose,
	/// weigh the effectors (0x142f54d50), count effectors below (0x142f56650), pass A (4 rounds) on the 14-particle body, the transfer
	/// (0x142f53860 / 0x142f54100), the limb pins (0x142f53260), pass B (8 rounds), the orientation effectors, the rotations from the places
	/// (0x142f51190) and the write-back (0x142f52390).
	/// </summary>
	public void Solve()
	{
		if ( LocalRotations.Length != Pose.Length ) LocalRotations = new Quaternion?[Pose.Length];
		Array.Clear( LocalRotations ); HipsLocalPosition = null;
		Prepare();
		WeighEffectors();
		CountBelow();
		BuildPassA();
		for ( int i = 0; i < PassAIterations; i++ ) PassAStep();
		if ( PassAIterations > 0 ) Transfer();
		PinEnds();
		for ( int i = 0; i < PassBIterations; i++ ) PassBStep();
		Orient();
		Rotations();
		WriteBack();
	}

	/// <summary>
	/// 0x142f50960's effector loop after pass B: each effector with F8 (+0x8, its orientation weight) &gt; 1.52588e-5 on a particle, of a type
	/// other than 0 / 10 (15 = the aim, below), turns that particle's rotation (its solved one if set, else the pose's) toward the effector's orientation by F8
	/// with the game's fast slerp; the target is negated only when the dot is below -0.5 (0x142f59d8f).
	/// </summary>
	void Orient()
	{
		int aim = -1;
		for ( int i = 0; i < Effectors.Length; i++ )
		{
			var e = Effectors[i];
			if ( !(e.F8 > 1.52588e-5f) || e.Particle < 0 || e.Particle >= 24 || e.Type == 10 || e.Type == 0 ) continue;
			if ( e.Type == 15 ) { aim = i; continue; }
			var p = Full[e.Particle]; var q0 = p.RotSet ? p.Rot : PoseRot( p.Index ); var q1 = e.Orientation;
			float x = Quaternion.Dot( q0, q1 ); if ( x < -0.5f ) { q1 = -q1; x = -x; }
			p.Rot = FastSlerp( q0, q1, x, e.F8 ); p.RotSet = true;
		}
		if ( aim >= 0 ) Aim( Effectors[aim] );
	}

	/// <summary>
	/// The aim effector (type 15; the last one with F8 &gt; 1.52588e-5, 0x142f57ff0): the turn r = slerp(base, its orientation, F8) * inverse(base)
	/// (0x142f51d00; base = its particle's rotation, solved or pose; no sign flip), then from that particle up its parents to (not including)
	/// Spine2 each rotation q becomes slerp(q, r q, w) (fast slerp, no sign flip), w = 1 then x 0.7 per joint.
	/// </summary>
	void Aim( Effector e )
	{
		var b0 = Full[e.Particle].RotSet ? Full[e.Particle].Rot : PoseRot( e.Particle );
		var m = FastSlerp( b0, e.Orientation, Quaternion.Dot( b0, e.Orientation ), e.F8 );
		var r = Hamilton( m, Quaternion.Conjugate( b0 ) );
		float w = 1;
		for ( int p = e.Particle, guard = 0; p >= 0 && p != SlotSpine2 && guard < 24; p = Full[p].Parent, guard++ )
		{
			var q = Full[p].RotSet ? Full[p].Rot : PoseRot( p ); var rq = Hamilton( r, q );
			Full[p].Rot = FastSlerp( q, rq, Quaternion.Dot( rq, q ), w ); Full[p].RotSet = true;
			w *= 0.7f;
		}
	}

	// the fast slerp's coefficient columns (0x141ab29a0, 0x141ab2a80, 0x141ab29c0, 0x141ab2a60): P_k(x) = ((A_k x + B_k) x + C_k) x + D_k
	static readonly float[] SlerpA = { 0.04319949448108673f, -0.03465123102068901f, -0.01439397782087326f, 0.005848706234246492f };
	static readonly float[] SlerpB = { -0.1783657670021057f, 0.08610323816537857f, 0.10792796313762665f, -0.015671897679567337f };
	static readonly float[] SlerpC = { 0.5642929673194885f, 0.5945658087730408f, -0.17304369807243347f, 0.014189627021551132f };
	static readonly float[] SlerpD = { 1.5709943771362305f, -0.6461396217346191f, 0.07949823886156082f, -0.004354103002697229f };

	/// <summary>
	/// The game's fast slerp (0x142f53470 with its coefficients from x = the dot): w(t) = (((P3 u + P2) u + P1) u + P0) t / (1 + x), u = t^2;
	/// q = w(1 - t) q0 + w(t) q1, normalised.
	/// </summary>
	static Quaternion FastSlerp( Quaternion q0, Quaternion q1, float x, float t )
	{
		float P0 = ((SlerpA[0] * x + SlerpB[0]) * x + SlerpC[0]) * x + SlerpD[0], P1 = ((SlerpA[1] * x + SlerpB[1]) * x + SlerpC[1]) * x + SlerpD[1];
		float P2 = ((SlerpA[2] * x + SlerpB[2]) * x + SlerpC[2]) * x + SlerpD[2], P3 = ((SlerpA[3] * x + SlerpB[3]) * x + SlerpC[3]) * x + SlerpD[3];
		float s = 1 / (1 + x), ta = 1 - t, ua = ta * ta, ub = t * t;
		float a = (((P3 * ua + P2) * ua + P1) * ua + P0) * ta * s, b = (((P3 * ub + P2) * ub + P1) * ub + P0) * t * s;
		return Quaternion.Normalize( new Quaternion( q0.X * a + q1.X * b, q0.Y * a + q1.Y * b, q0.Z * a + q1.Z * b, q0.W * a + q1.W * b ) );
	}

	/// <summary>
	/// 0x142f51190: rotations from the places. For each particle with effectors below it (+0x94 &gt; 0) and a parent (Spine2's children only
	/// through the Neck), the swing taking its pose bone (from the parent) onto its solved bone (0x142f528c0) is accumulated into the parent
	/// (0x142f4ec10: first q, then acc * q). Spine2 gets the Neck's swing twice more (0x142f52150, a loop of two in the code). Then each parent
	/// with swings and no rotation yet: one swing: acc * pose; more: the fast slerp from the pose to acc * pose by 1 / count.
	/// </summary>
	void Rotations()
	{
		int neck = SlotNeck, spine2 = Full[neck].Parent;
		for ( int i = 1; i < 24; i++ )
		{
			var p = Full[i]; int par = p.Parent;
			if ( par < 0 || p.Children <= 0 ) continue;
			if ( par == spine2 && i != neck ) continue;
			Accumulate( Full[par], Swing( PosePos( par ), PosePos( i ), Full[par].Pos, p.Pos ) );
		}
		if ( spine2 >= 0 )
			for ( int k = 0; k < 2; k++ )
			{
				var a = PosePos( neck ) - PosePos( spine2 ); var q = Quaternion.Identity;
				if ( a.Length() < 1e-5f ) q = new Quaternion( 0, 0, 0, 0 );
				else ShortestArcInto( Dir( a ), Dir( Full[neck].Pos - Full[spine2].Pos ), ref q );
				Accumulate( Full[spine2], q );
			}
		for ( int i = 0; i < 24; i++ )
		{
			int par = Full[i].Parent; if ( par < 0 ) continue;
			var pp = Full[par]; if ( pp.AccCount <= 0 || pp.RotSet ) continue;
			var r = PoseRot( par ); var m = Hamilton( pp.Acc, r );
			pp.Rot = pp.AccCount < 2 ? m : FastSlerp( r, m, Quaternion.Dot( r, m ), 1f / pp.AccCount ); pp.RotSet = true;
		}
	}

	static void Accumulate( Particle p, Quaternion q ) { p.Acc = p.AccCount == 0 ? q : Hamilton( p.Acc, q ); p.AccCount++; }

	/// <summary>
	/// 0x142f528c0 (one lane): a = (child - parent) in the pose, b = solved, both normalised (zero below 1.52588e-5); |a x b| &lt; 1e-4: identity;
	/// else (sin(t/2) axis, cos(t/2)), t = acos(a.b), faded from identity by |a x b| / 0.001 below 0.001 (a plain blend). The game uses vector
	/// approximations of acos and sin / cos (0x142f4fa50 / 0x142f56c80); exact functions here.
	/// </summary>
	static Quaternion Swing( Vector3 parentPose, Vector3 childPose, Vector3 parentNow, Vector3 childNow )
	{
		var a = childPose - parentPose; float la = a.Length(); a = la >= 1.52588e-5f ? a / la : Vector3.Zero;
		var b = childNow - parentNow; float lb = b.Length(); b = lb >= 1.52588e-5f ? b / lb : Vector3.Zero;
		var axis = Vector3.Cross( a, b ); float l = axis.Length(); if ( l < 1e-4f ) return Quaternion.Identity;
		float t = MathF.Acos( Math.Clamp( Vector3.Dot( a, b ), -1, 1 ) ), sn = MathF.Sin( t * 0.5f );
		var q = new Quaternion( axis / l * sn, MathF.Cos( t * 0.5f ) );
		if ( l < 0.001f ) { float f = Math.Clamp( l / 0.001f, 0, 1 ); q = new Quaternion( q.X * f, q.Y * f, q.Z * f, (q.W - 1) * f + 1 ); }
		return q;
	}

	/// <summary>
	/// 0x142f52390: from Hips (the root slot) on, each particle with a solved rotation: local = inverse(the parent's rotation: its solved one
	/// when set, else the rig parent's pose rotation) * own, normalised; the Hips also write their local place (inverse parent rotation times
	/// (place - parent place), over the parent's scale). Faith's feature has EnableFPS1pRigHack / EnableBFRollJointHack off, so the limb
	/// twist path (0x142f4fd40) is not taken.
	/// </summary>
	void WriteBack()
	{
		for ( int i = SlotHips; i < 24; i++ )
		{
			var p = Full[i]; if ( !p.RotSet || p.Joint < 0 || p.Joint >= LocalRotations.Length ) continue;
			int rigParent = p.Joint < RigParents.Length ? RigParents[p.Joint] : -1;
			var parentRot = p.Parent >= 0 && Full[p.Parent].RotSet ? Full[p.Parent].Rot
				: rigParent >= 0 ? Quaternion.CreateFromRotationMatrix( Pose[rigParent] ) : Quaternion.Identity;
			if ( i == SlotHips && rigParent >= 0 )
			{
				var pm = Pose[rigParent]; var pr = Quaternion.CreateFromRotationMatrix( pm ); float sc = new Vector3( pm.M11, pm.M12, pm.M13 ).Length();
				HipsLocalPosition = Vector3.Transform( p.Pos - pm.Translation, Quaternion.Conjugate( pr ) ) / (sc > 0 ? sc : 1);
			}
			LocalRotations[p.Joint] = Quaternion.Normalize( Hamilton( Quaternion.Conjugate( parentRot ), p.Rot ) );
		}
	}

	// ---- pass A -> the full set (0x142f53860, 0x142f54100, 0x142f57a90) ----

	/// <summary>
	/// 0x142f53860: the full set follows pass A. d0 = pass-A hips - full hips; dL / dR = pass-A up-leg + (full up-legs' midpoint - full hips)
	/// - full up-leg (Faith's hips joint sits on that midpoint, so this is the up-leg's own move). If any is above 1.52588e-5 (squared; dL only
	/// tested when d0 is not), every full particle moves by dL (left leg), dR (right leg) or d0 (the rest), by its joint type, its poles with it.
	/// The chest rotation starts as Spine2's pose rotation (Neck's parent) with no shoulder turn; then <see cref="TransferSpine"/>.
	/// </summary>
	void Transfer()
	{
		ChestRotation = PoseRot( Full[SlotNeck].Parent ); ShoulderTurn = Quaternion.Identity; ChestTurned = false;
		var hips = Full[SlotHips].Pos; var L = Full[SlotLeftUpLeg].Pos; var R = Full[SlotRightUpLeg].Pos;
		var d0 = A[0].Pos - hips; var mid = (R - L) * 0.5f + L - hips;
		var dL = A[1].Pos + mid - L; var dR = A[4].Pos + mid - R;
		const float eps = 1.52588e-5f;
		float test = d0.LengthSquared(); if ( test <= eps ) test = dL.LengthSquared();
		if ( !(test > eps || dR.LengthSquared() > eps) ) return;
		foreach ( var p in Full )
		{
			int part = p.Type < PartOfType.Length ? PartOfType[p.Type] : 5;
			var d = part == 3 ? dL : part == 4 ? dR : d0;
			p.Pos += d; p.PosSet = true;
			if ( p.Limit >= 0 ) { var pole = Poles[p.Limit]; if ( pole.Has0 ) { pole.P0 += d; if ( pole.Has1 ) pole.P1 += d; } }
		}
		TransferSpine();
	}

	/// <summary>
	/// 0x142f54100, when the pass-A chest F moved from its start F0 (squared distance >= 1.52588e-5): the spine from Spine2 down to (not
	/// including) Spine re-laid along a curve by arc length t (from F0's distance to Spine2, over the chain to the hips): p(t) = F + b t + a t^2,
	/// the parabola through the chest (t 0), Spine moved with the hips (t u) and the pass-A hips (t 1), averaged with the line through F and
	/// that Spine (a / 2, (b + (B - F) / u) / 2); each particle moved toward it by the pass-A stretch. The Neck placed on the curve at its own
	/// length from Spine2 (blended likewise); the head chain (Head up to Neck) turned with the neck about Spine2 (unless flag 0x800). Chest
	/// rotation = the arc from the old (F0 - Spine2) to the new (F - Spine2) times Spine2's pose rotation, then the shoulder turn (the arc
	/// from the old LeftArm - RightArm axis to the pass-A one) in front. Each arm (hand up to its arm) moved by the pass-A shoulder's move;
	/// each shoulder (the arm's parent) moved with the neck and turned by the shoulder turn about F. Then the chest tetrahedron (0x142f57a90).
	/// Otherwise the chest rotation stays Spine2's pose rotation.
	/// </summary>
	void TransferSpine()
	{
		var F = A[7].Pos; var F0 = chestStart;
		if ( !((F - F0).LengthSquared() >= 1.52588e-5f) ) return;
		int neck = SlotNeck, s2 = Full[neck].Parent, spine = SlotSpine; if ( s2 < 0 ) return;
		var axisOld = Dir( Full[SlotLeftArm].Pos - Full[SlotRightArm].Pos );
		var S2old = Full[s2].Pos;
		var B = Full[spine].Pos + (A[0].Pos - Full[SlotHips].Pos);
		float chain = 0; for ( int p = s2; p != spine && p >= 0; p = Full[p].Parent ) chain += Full[p].Length;
		var AF = A[0].Pos - F;
		float r0 = (F0 - S2old).Length(), Lc = chain + r0, total = Lc + Full[spine].Length, u = Lc / total;
		Vector3 a = Vector3.Zero, b = AF;
		if ( !(u < 1.52588e-5f || 1 - u < 1.52588e-5f) ) { float k = 1 / ((u - 1) * u); a = ((B - F) - u * AF) * k; b = AF - a; }
		a *= 0.5f; b += ((B - F) * (1 / u) - b) * 0.5f;
		float run = r0;
		for ( int p = s2; p != spine && p >= 0; p = Full[p].Parent )
		{
			float t = run / total; var target = F + b * t + a * (t * t);
			Full[p].Pos += (target - Full[p].Pos) * stretch; Full[p].PosSet = true;
			run += Full[p].Length;
		}
		var S2new = Full[s2].Pos; var neckOld = Full[neck].Pos;
		float tn = (r0 - Full[neck].Length) / total;
		var c = F + b * tn + a * (tn * tn) - S2new;
		var neckNew = (Dir( c ) * Full[neck].Length + S2new - neckOld) * stretch + neckOld;
		Full[neck].Pos = neckNew;
		// the game's arc output starts as zeros (0x142f54100: uStack_108 / 100), and the chest arc below reuses it (left as is when degenerate)
		var q = new Quaternion( 0, 0, 0, 0 ); ShortestArcInto( Dir( neckOld - S2old ), Dir( neckNew - S2new ), ref q );
		if ( (Flags & 0x800) == 0 )
			for ( int p = SlotHead; p != neck && p >= 0; p = Full[p].Parent ) Full[p].Pos = S2new + Vector3.Transform( Full[p].Pos - S2old, q );
		ShortestArcInto( Dir( F0 - S2old ), Dir( F - S2new ), ref q );
		ChestRotation = Hamilton( q, PoseRot( s2 ) );
		ShoulderTurn = ShortestArc( axisOld, Dir( A[8].Pos - A[11].Pos ) ); ChestTurned = true;
		ChestRotation = Hamilton( ShoulderTurn, ChestRotation );
		var neckMove = neckNew - neckOld;
		foreach ( var (hand, arm, pa) in new[] { (SlotLeftHand, SlotLeftArm, 8), (SlotRightHand, SlotRightArm, 11) } )
		{
			int shoulder = Full[arm].Parent; var d = A[pa].Pos - Full[arm].Pos;
			for ( int p = hand; p != shoulder && p >= 0; p = Full[p].Parent ) Full[p].Pos += d;
			if ( shoulder >= 0 ) Full[shoulder].Pos = F + Vector3.Transform( Full[shoulder].Pos + neckMove - F, ShoulderTurn );
		}
		ChestRigid();
	}

	/// <summary>
	/// 0x142f57a90: the chest tetrahedron's six pairs put back to their rest distances in order: a pair with the anchor (Spine2) moves only
	/// the other by (1 - L/|d|) / sqrt 2 (0x142f5a580: the CRT's sqrtf(2)); otherwise both move half (0x142f5a650). Distances are xyz lengths.
	/// </summary>
	void ChestRigid()
	{
		int anchor = ChestSlots[0];
		for ( int i = 0; i < 6; i++ )
		{
			int a = ChestSlots[ChestPairs[i].A], b = ChestSlots[ChestPairs[i].B]; float L = chestRest[i];
			if ( a == anchor ) TowardOne( b, a, L ); else if ( b == anchor ) TowardOne( a, b, L ); else TowardBoth( a, b, L );
		}
	}

	/// <summary>0x142f5a580: only `move` goes toward `fixedOne` by (1 - L/|d|) / sqrt 2, when |d| &gt; 1e-6.</summary>
	void TowardOne( int move, int fixedOne, float L )
	{
		var d = Full[fixedOne].Pos - Full[move].Pos; float len = d.Length(); if ( !(len > 1e-6f) ) return;
		Full[move].Pos += d * ((1 / MathF.Sqrt( 2 )) * (1 - L / len)); Full[move].PosSet = true;
	}

	/// <summary>0x142f5a650: both move half of (1 - L/|d|), when |d| &gt; 1e-6.</summary>
	void TowardBoth( int i, int j, float L )
	{
		var d = Full[j].Pos - Full[i].Pos; float len = d.Length(); if ( !(len > 1e-6f) ) return;
		float k = (1 - L / len) * 0.5f; Full[i].Pos += d * k; Full[j].Pos -= d * k; Full[i].PosSet = Full[j].PosSet = true;
	}

	/// <summary>The Hamilton product a * b (b first, then a), as the game composes rotations.</summary>
	static Quaternion Hamilton( Quaternion a, Quaternion b ) => new(
		a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
		a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
		a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
		a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z );

	// ---- pass B (the full set) ----

	/// <summary>Pass B's flags (+0x40): 2 = the feet by chain walks (with 0x142f570c0 under 1, not read), 4 = the stretch ease in the pins. Source not traced: 0.</summary>
	public int PassBFlags;

	/// <summary>0x142f53260: before pass B, the LeftFoot / LeftHand / RightFoot / RightHand particles whose effector has weight &gt; 0 pinned on their targets.</summary>
	void PinEnds()
	{
		foreach ( int s in new[] { SlotLeftFoot, SlotLeftHand, SlotRightFoot, SlotRightHand } )
			if ( Full[s].Effector is var e && e >= 0 && Effectors[e].Weight > 0 ) Pin( s, Effectors[e].Target );
	}

	/// <summary>
	/// 0x142f4f120: a limb end onto T. a = (E - R)^ now, b = (T - R)^ (R = the end's grandparent); the span c = |E - R| against d = |T - R|: c &gt; d
	/// bends the mid more (0x142f4f350, ratio c / d); else with flag 4 and d past 0.98 of the reach the mid eases straighter (0x142f4f290);
	/// then the limb swings about R onto T (0x142f4f6a0). (Zero spans would divide by zero in the game: skipped here.)
	/// </summary>
	void Pin( int end, Vector3 T )
	{
		int mid = Full[end].Parent, root = mid >= 0 ? Full[mid].Parent : -1; if ( root < 0 ) return;
		var R = Full[root].Pos; var ea = Full[end].Pos - R; var tb = T - R; float c = ea.Length(), d = tb.Length();
		if ( !(c > 0) || !(d > 0) ) return;
		var n = ea / c; var bn = tb / d;
		if ( c > d ) BendMore( end, n, c / d );
		else if ( (PassBFlags & 4) != 0 ) { float L = Full[mid].Length + Full[end].Length; if ( L * 0.98f < d ) StretchEase( end, n, (d / L - 0.98f) / 0.02f ); }
		Place( end, T, n, bn );
	}

	/// <summary>
	/// 0x142f4f350: the mid placed for a span shorter by `ratio`: v = M - R split along n (a = v.n) and across (normalised by 1/(|across| +
	/// 1e-6)); for the feet the across direction blends from the knee's bend-plane normal ((P0 - M) x v, normalised, negated for the left
	/// foot) toward it by clamp(|across| / 0.1); f = 1 below 1.01, eased to the ratio by 1.02, the ratio above; M = R + n a / f + across
	/// sqrt(L1^2 - (a/f)^2) (0 when a/f &gt;= L1). The pole follows the knee.
	/// </summary>
	void BendMore( int end, Vector3 n, float ratio )
	{
		int mid = Full[end].Parent, root = Full[mid].Parent; var M = Full[mid].Pos; var R = Full[root].Pos;
		var v = M - R; float along = Vector3.Dot( n, v ); var across = v - n * along; float len = across.Length();
		across *= 1 / (len + 1e-6f);
		if ( (end == SlotLeftFoot || end == SlotRightFoot) && Full[end].Limit >= 0 && Poles[Full[end].Limit].Has0 )
		{
			var normal = Dir( Vector3.Cross( Poles[Full[end].Limit].P0 - M, v ) ); if ( end == SlotLeftFoot ) normal = -normal;
			float bl = Math.Clamp( len / 0.1f, 0, 1 );
			across = (across - normal) * bl + normal;
		}
		float f = 1; if ( ratio >= 1.01f ) { f = ratio; if ( ratio < 1.02f ) f = (ratio - 1) * ((ratio - 1.01f) / 0.00999999f) + 1; }
		float L1 = Full[mid].Length, a = along / f, h = a < L1 ? MathF.Sqrt( L1 * L1 - a * a ) : 0;
		var Mn = R + n * a + across * h;
		PoleFollow( end, Mn - M ); Full[mid].Pos = Mn;
	}

	/// <summary>0x142f4f290: the mid moved by -min(f, 0.999) times the part of (M - R) across n; the pole follows.</summary>
	void StretchEase( int end, Vector3 n, float f )
	{
		int mid = Full[end].Parent, root = Full[mid].Parent; var v = Full[mid].Pos - Full[root].Pos;
		var d = -MathF.Min( f, 0.999f ) * (v - n * Vector3.Dot( n, v ));
		Full[mid].Pos += d; PoleFollow( end, d );
	}

	/// <summary>0x142f4f6a0: q = the arc a -&gt; b; M = R + q (M - R); E = T; the poles turned about R by q.</summary>
	void Place( int end, Vector3 T, Vector3 a, Vector3 b )
	{
		int mid = Full[end].Parent, root = Full[mid].Parent; var R = Full[root].Pos; var q = ShortestArc( a, b );
		Full[mid].Pos = R + Vector3.Transform( Full[mid].Pos - R, q ); Full[end].Pos = T;
		if ( Full[end].Limit >= 0 )
		{
			var pole = Poles[Full[end].Limit];
			if ( pole.Has0 ) pole.P0 = R + Vector3.Transform( pole.P0 - R, q );
			if ( pole.Has1 ) pole.P1 = R + Vector3.Transform( pole.P1 - R, q );
		}
	}

	/// <summary>0x142f53be0: the joint's poles moved by d (P0 when it has one, P1 when it has the second).</summary>
	void PoleFollow( int joint, Vector3 d )
	{
		if ( Full[joint].Limit < 0 ) return; var pole = Poles[Full[joint].Limit];
		if ( pole.Has0 ) pole.P0 += d; if ( pole.Has1 ) pole.P1 += d;
	}

	/// <summary>
	/// One pass-B round (0x142f588b0). With hand / head effectors (weights of LeftHand, RightHand, Head; -1 without one), up to 2 rounds: the
	/// two hand chains walked (0x142f56df0, weights summed), the head chain (0x142f59fb0) with the chest made rigid after a pin (0x142f578a0),
	/// then the spine chain walked with min(their sum, 1) when that is &gt; 0, the chest rigid again after a pin. Then the feet chains
	/// (0x142f5a170, flag 2 off; the flag-2 walk is not ported).
	/// </summary>
	void PassBStep()
	{
		float Weight( int slot ) => Full[slot].Effector is var e && e >= 0 ? Effectors[e].Weight : -1;
		float wL = Weight( SlotLeftHand ), wR = Weight( SlotRightHand ), wH = Weight( SlotHead );
		for ( int round = 0; (wL > 0 || wR > 0 || wH > 0) && round < 2; round++ )
		{
			float sum = 0;
			if ( wL > 0 || wR > 0 ) foreach ( var c in HandChains ) sum += Walk( c, 0 );
			float h = 0;
			if ( wH > 0 ) { h = Walk( HeadChain, 0 ); if ( h > 0 ) ChestRigidB(); }
			h += sum;
			if ( h > 1 || h > 0 ) { if ( Walk( SpineChain, MathF.Min( h, 1 ) ) > 0 ) ChestRigidB(); }
		}
		if ( (PassBFlags & 2) == 0 ) foreach ( var c in FootChains ) FootChain( c );
	}

	/// <summary>
	/// 0x142f59fb0 (one chain; 0x142f56df0 = the hand chains with w = 0, summed): from the start up to the end: an effector with weight &gt; 0
	/// pins the particle on its target and its weight becomes w; a joint with both poles gets the pole limit (0x142f57bd0); once w &gt; 0
	/// each link goes back to its rest length: only the child moves ((1 - L/|d|)/sqrt 2, 0x142f59ed0) when the parent is the chain end or
	/// LeftArm / RightArm, else both half (0x142f57010). Returns w.
	/// </summary>
	float Walk( (int Start, int End) chain, float w )
	{
		int end = chain.End, p = chain.Start;
		for ( int guard = 0; p != end && p >= 0 && guard < 24; guard++ )
		{
			int e = Full[p].Effector;
			if ( e >= 0 && Effectors[e].Weight > 0 ) { Full[p].Pos = Effectors[e].Target; w = Effectors[e].Weight; }
			if ( Full[p].Limit >= 0 && Poles[Full[p].Limit] is { Has0: true, Has1: true } ) PoleLimit( p );
			int par = Full[p].Parent;
			if ( w > 0 && par >= 0 )
			{
				float L = Full[p].Length;
				if ( par == end || par == SlotLeftArm || par == SlotRightArm ) OnlyChild( p, par, L ); else BothHalf( p, par, L );
			}
			p = par;
		}
		return w;
	}

	/// <summary>0x142f59ed0: only the child c moves toward p: k = (1 - L/|d|)/sqrt 2 (|d| &gt;= 1.52588e-5; else k = -1/sqrt 2, literally).</summary>
	void OnlyChild( int c, int p, float L )
	{
		var d = Full[p].Pos - Full[c].Pos; float len = d.Length();
		float k = len >= 1.52588e-5f ? (1 - L / len) / MathF.Sqrt( 2 ) : -1 / MathF.Sqrt( 2 );
		Full[c].Pos += d * k;
	}

	/// <summary>0x142f57010: d = p - c; |d| &gt;= 1e-6: k = (1 - L/|d|)/2, c += k d, p -= k d.</summary>
	void BothHalf( int c, int p, float L )
	{
		var d = Full[p].Pos - Full[c].Pos; float len = d.Length(); if ( !(len >= 1e-6f) ) return;
		float k = (1 - L / len) * 0.5f; Full[c].Pos += d * k; Full[p].Pos -= d * k;
	}

	/// <summary>
	/// 0x142f57bd0 with 0x142f5a3a0 / 0x142f58330: the pole limit at an end i. For each side k: copies of i and of its grandparent g; the
	/// pole P_k corrected against i (both half to ToEnd[k], 0x142f58590) and, separately, against g (only P moves, full, 0x142f57580, when g is
	/// an up-leg (type 2 / 5); else both half, 0x142f58590; to ToRoot[k]); P_k = the mean of the two. Then i = the mean of its two copies, g
	/// likewise, the mid = the knee point between P0 and P1 (kept at ToMid0 + ToMid1 apart, both half; at ToMid0 / (ToMid0 + ToMid1)).
	/// </summary>
	void PoleLimit( int i )
	{
		var pole = Poles[Full[i].Limit]; int mid = Full[i].Parent, g = mid >= 0 ? Full[mid].Parent : -1; if ( g < 0 ) return;
		Span<Vector3> ic = stackalloc Vector3[2], gc = stackalloc Vector3[2];
		for ( int k = 0; k < 2; k++ )
		{
			var ii = Full[i].Pos; var gg = Full[g].Pos; var P = k == 0 ? pole.P0 : pole.P1;
			var Pa = P; Both( ref ii, ref Pa, pole.ToEnd[k] );
			var Pb = P;
			if ( Full[g].Type == 2 || Full[g].Type == 5 ) OnlyB( gg, ref Pb, pole.ToRoot[k], 1 ); else Both( ref gg, ref Pb, pole.ToRoot[k] );
			var Pk = Pa + (Pb - Pa) * 0.5f; if ( k == 0 ) pole.P0 = Pk; else pole.P1 = Pk;
			ic[k] = ii; gc[k] = gg;
		}
		float span = pole.ToMid[0] + pole.ToMid[1];
		var P0 = pole.P0; var P1 = pole.P1; Both( ref P0, ref P1, span ); pole.P0 = P0; pole.P1 = P1;
		var knee = P0 + (P1 - P0) * (pole.ToMid[0] / span);
		Full[i].Pos = ic[0] + (ic[1] - ic[0]) * 0.5f;
		Full[mid].Pos = knee;
		Full[g].Pos = gc[0] + (gc[1] - gc[0]) * 0.5f;
	}

	/// <summary>0x142f58590: d = b - a; k = (1 - (L + 1e-6)/(|d| + 1e-6)) / 2; a += k d; b -= k d.</summary>
	static void Both( ref Vector3 a, ref Vector3 b, float L )
	{
		var d = b - a; float k = (1 - (L + 1e-6f) / (d.Length() + 1e-6f)) * 0.5f; a += d * k; b -= d * k;
	}

	/// <summary>0x142f57580: only b moves: k = (1 - (L + 1e-6)/(|d| + 1e-6)) * 2w / (w + 1); b -= k d (d = b - a).</summary>
	static void OnlyB( Vector3 a, ref Vector3 b, float L, float w )
	{
		var d = b - a; float k = (1 - (L + 1e-6f) / (d.Length() + 1e-6f)) * 2 * w / (w + 1); b -= d * k;
	}

	/// <summary>
	/// 0x142f578a0: the chest tetrahedron made rigid from the places now: for each pair a copy of both put back to the rest distance (with
	/// the anchor: only the other moves, k = (1 - (L + 1e-6)/(|d| + 1e-6)) * 2, 0x142f57d10; else both half, 0x142f58590); each of the four
	/// = the sum of its three copies / 3.
	/// </summary>
	void ChestRigidB()
	{
		int anchor = ChestSlots[0]; Span<Vector3> acc = stackalloc Vector3[4];
		for ( int i = 0; i < 6; i++ )
		{
			var (ia, ib) = ChestPairs[i]; int a = ChestSlots[ia], b = ChestSlots[ib]; float L = chestRest[i];
			var A = Full[a].Pos; var B = Full[b].Pos;
			if ( a == anchor ) B -= (B - A) * ((1 - (L + 1e-6f) / ((B - A).Length() + 1e-6f)) * 2);
			else if ( b == anchor ) A -= (A - B) * ((1 - (L + 1e-6f) / ((A - B).Length() + 1e-6f)) * 2);
			else Both( ref A, ref B, L );
			acc[ia] += A * 0.333333f; acc[ib] += B * 0.333333f;
		}
		for ( int i = 0; i < 4; i++ ) Full[ChestSlots[i]].Pos = acc[i];
	}

	/// <summary>
	/// 0x142f5a170 (and its inlined copy for the second chain): from the toe up to the up-leg, a carried place: an effector with weight &gt; 0
	/// sets it to the target (and the weight latches). Before any pin the carried place is just the parent's. After: d = parent - carried;
	/// |d| &gt; 1e-6: at the last link only the child moves (child = carried + d (1 - L/|d|)/sqrt 2); otherwise child = carried + d k and
	/// the carried place becomes parent - d k (k = (1 - L/|d|)/2); the parent itself is written when it is the child of the next link.
	/// </summary>
	void FootChain( (int Start, int End) chain )
	{
		int end = chain.End, p = chain.Start; var carry = Full[p].Pos; float w = -1;
		for ( int guard = 0; p != end && p >= 0 && guard < 24; guard++ )
		{
			int e = Full[p].Effector;
			if ( e >= 0 && Effectors[e].Weight > 0 ) { carry = Effectors[e].Target; w = Effectors[e].Weight; }
			int par = Full[p].Parent; if ( par < 0 ) break;
			var parentPos = Full[par].Pos;
			if ( w > 0 )
			{
				var d = parentPos - carry; float len = d.Length(), L = Full[p].Length;
				if ( len > 1e-6f )
				{
					if ( par == end ) { Full[p].Pos = carry + d * ((1 - L / len) / MathF.Sqrt( 2 )); }
					else { float k = (1 - L / len) * 0.5f; Full[p].Pos = carry + d * k; parentPos -= d * k; }
				}
			}
			carry = parentPos; p = par;
		}
	}

	// ---- the two-bone solve (0x142f5a8b0 / 0x142f5aa10 with 0x142f52ce0 / 0x142f50da0) ----

	/// <summary>Places a limb: end on T, root on R, the mid by <see cref="TwoBoneMid"/> keeping its bend; out of reach on the straight line.</summary>
	static void TwoBone( Particle[] set, Vector3 T, Vector3 R, int end )
	{
		var E = set[end]; var M = set[E.Parent]; var Rt = set[M.Parent];
		if ( !TwoBoneMid( T, R, M.Pos - Rt.Pos, E.Pos - Rt.Pos, M.Length, E.Length, out var mid ) ) mid = T + (R - T) * (E.Length / (M.Length + E.Length));
		E.Pos = T; M.Pos = mid; Rt.Pos = R;
	}

	/// <summary>
	/// The mid joint for a root R and end target T: the bend kept as an angle about the root-to-end axis measured from a reference perpendicular
	/// ((-1, 0, 0) with its part along the axis removed; 0x142f52ce0), rebuilt with the law of cosines (0x142f50da0): cosA = (d^2 + L1^2 - L2^2) /
	/// (2 d L1). False when out of reach.
	/// </summary>
	static bool TwoBoneMid( Vector3 T, Vector3 R, Vector3 midNow, Vector3 endNow, float L1, float L2, out Vector3 mid )
	{
		mid = default; var t = T - R; float d = t.Length();
		if ( !(d < L1 + L2) || d <= 1.52588e-5f ) return false;
		var axis = t / d; float cosA = (d * d + L1 * L1 - L2 * L2) / (2 * d * L1); float sinA = MathF.Sqrt( MathF.Max( 0, 1 - cosA * cosA ) );
		float angle = BendAngle( endNow, midNow );
		var p = Reference( axis ); float s = MathF.Sin( angle ), c = MathF.Sqrt( MathF.Max( 0, 1 - s * s ) );
		var dir = Vector3.Cross( axis, p ) * s + p * c;
		mid = R + dir * (sinA * L1) + axis * (cosA * L1);
		return true;
	}

	/// <summary>The reference perpendicular to an axis: (-1, 0, 0) without its part along it, normalised.</summary>
	static Vector3 Reference( Vector3 axis ) { var r = new Vector3( -1, 0, 0 ); return Dir( r - axis * Vector3.Dot( r, axis ) ); }

	/// <summary>
	/// The bend now (0x142f52ce0): the mid's offset from the root-end line as an angle from the reference perpendicular (the game uses a fast
	/// arccos with the sign of the second component; atan2 here). As the rebuild takes the cosine positive (angles past 90 deg fold), the
	/// game rebuilds the current mid with +sin and -sin and keeps the sign whose mid lies nearer the real one.
	/// </summary>
	static float BendAngle( Vector3 endNow, Vector3 midNow )
	{
		float L = endNow.Length(); if ( L <= 1.52588e-5f ) return 0;
		var axis = endNow / L; var p = Reference( axis ); var x = Vector3.Cross( axis, p );
		var off = midNow - axis * Vector3.Dot( midNow, axis );
		float angle = MathF.Atan2( Vector3.Dot( off, x ), Vector3.Dot( off, p ) );
		float s = MathF.Sin( angle ), c = MathF.Sqrt( MathF.Max( 0, 1 - s * s ) ), r = off.Length();
		var along = axis * Vector3.Dot( midNow, axis );
		var plus = along + (x * s + p * c) * r; var minus = along + (-x * s + p * c) * r;
		return Vector3.DistanceSquared( minus, midNow ) < Vector3.DistanceSquared( plus, midNow ) ? -angle : angle;
	}

	static Vector3 Dir( Vector3 v ) { float l = v.Length(); return l > 1.52588e-5f ? v / l : Vector3.Zero; }

	/// <summary>
	/// 0x142f55770: the shortest arc from a to b (both unit). |a x b| (a true length: sqrtps at 0x142f557de) below 1.52588e-5: no arc (the
	/// caller's quaternion is left as it was: <see cref="ShortestArcInto"/>; identity here); q = (sin(angle/2) axis/|axis|, sqrt(1 - sin^2)),
	/// angle = acos(min(a.b, 1)); below 0.001 slerped from identity by |axis| / 0.001 (<see cref="SlerpFromIdentity"/>).
	/// </summary>
	static Quaternion ShortestArc( Vector3 a, Vector3 b ) { var q = Quaternion.Identity; ShortestArcInto( a, b, ref q ); return q; }

	static void ShortestArcInto( Vector3 a, Vector3 b, ref Quaternion q )
	{
		var axis = Vector3.Cross( a, b ); float l = axis.Length(); if ( !(l >= 1.52588e-5f) ) return;
		float angle = MathF.Acos( MathF.Min( Vector3.Dot( a, b ), 1 ) ); float s = MathF.Sin( angle * 0.5f );
		var r = new Quaternion( axis * (s / l), MathF.Sqrt( MathF.Max( 0, 1 - s * s ) ) );
		if ( l < 0.001f ) r = SlerpFromIdentity( r, l / 0.001f );
		q = r;
	}

	/// <summary>The game's slerp from identity to q by t: sign-matched; a true slerp when cos &lt;= 0.996195 (5 deg), else normalised lerp.</summary>
	static Quaternion SlerpFromIdentity( Quaternion q, float t )
	{
		float c = q.W; if ( c < 0 ) { q = -q; c = -c; }
		float wa, wb;
		if ( c <= 0.996195f ) { float th = MathF.Acos( c ), sn = MathF.Sin( th ); wa = MathF.Sin( (1 - t) * th ) / sn; wb = MathF.Sin( t * th ) / sn; }
		else { wa = 1 - t; wb = t; }
		var r = new Quaternion( q.X * wb, q.Y * wb, q.Z * wb, wa + q.W * wb );
		return c <= 0.996195f ? r : Quaternion.Normalize( r );
	}

	Vector3 PosePos( int slot ) => SlotJoint[slot] >= 0 && SlotJoint[slot] < Pose.Length ? Pose[SlotJoint[slot]].Translation : Vector3.Zero;
	Quaternion PoseRot( int slot ) => SlotJoint[slot] >= 0 && SlotJoint[slot] < Pose.Length ? Quaternion.CreateFromRotationMatrix( Pose[SlotJoint[slot]] ) : Quaternion.Identity;

	/// <summary>
	/// 0x142f552c0: pole point k of a limb (its end slot): the mid joint's pose place + its rotation * (0, 0, s), s = 0.15 for k = 0, -0.15
	/// for k = 1, negated for the feet (4 / 7), negated again unless the END's joint type (record +0xc) is 0xe or 7 (the right hand / foot:
	/// the record's [1] flag); its lengths to the end, mid and root (0x142f55550).
	/// </summary>
	void MakePole( int end, int k )
	{
		int mid = Full[end].Parent, root = mid >= 0 ? Full[mid].Parent : -1; if ( mid < 0 || root < 0 ) return;
		float s = k == 1 ? -0.15f : 0.15f; if ( end == SlotLeftFoot || end == SlotRightFoot ) s = -s;
		bool flipped = Full[end].Type == 0xe || Full[end].Type == 7; if ( !flipped ) s = -s;
		var p = PosePos( mid ) + Vector3.Transform( new Vector3( 0, 0, s ), PoseRot( mid ) );
		var pole = Poles[Full[end].Limit];
		if ( k == 0 ) { pole.P0 = p; pole.Has0 = true; } else { pole.P1 = p; pole.Has1 = true; }
		pole.Flipped = flipped;
		pole.ToEnd[k] = Vector3.Distance( p, PosePos( end ) ); pole.ToMid[k] = Vector3.Distance( p, PosePos( mid ) ); pole.ToRoot[k] = Vector3.Distance( p, PosePos( root ) );
	}
}
