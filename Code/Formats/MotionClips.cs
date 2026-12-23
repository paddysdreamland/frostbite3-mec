using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// An animation that carries its character along: the pose on the spot, and beside it the way and the turn the clip makes, so
/// that whoever plays it can move the body by just that much and the feet stay where they tread.
/// </summary>
public sealed class MotionClip
{
	public string Name; public float FrameRate;
	/// <summary>Bones relative to their parents, the body over its starting place and looking as it did at the start.</summary>
	public Matrix4x4[][] Frames;
	/// <summary>Where the body has come to by each frame, in metres, as seen from the start: Z ahead, X to its left.</summary>
	public Vector3[] Way;
	/// <summary>How far it has turned by then, in radians, to its left positive.</summary>
	public float[] Turn;
	/// <summary>
	/// How high the root has come by each frame, in metres over its start: what a vault rises over, a climb up, a jump down falls. Way and the frames
	/// leave it out (a body stands on the floor it is on); only what goes over a path link uses it. Null where nobody kept it.
	/// </summary>
	public float[] Lift;
	public float LiftAt( float seconds ) { if ( Lift is null ) return 0; var (i, f) = At( seconds ); return Lift[i] + (Lift[i + 1] - Lift[i]) * f; }
	/// <summary>
	/// Where the "Connect" bone is in each frame, in the model as <see cref="Frames"/> has it: the point a timeline attaches the character
	/// by (a habitat's locator). The lair's clips are taken around it, so the body walks away from a Connect that stays where it is. Null
	/// if the rig has none; not kept up by <see cref="Align"/> or <see cref="FaceAhead"/>.
	/// </summary>
	public Matrix4x4[] Anchor;
	/// <summary>The clip's foot-plant channels by name (LeftFoot.vel / .height, LeftToeBase.vel / .height and the right ones: the AnimRig's
	/// LVelocityRig / RVelocityRig values the foot-plant feature reads); one value where it never changes. Null where the clip has none.</summary>
	public Dictionary<string, float[]> Numbers;
	public Matrix4x4? AnchorAt( float seconds ) { if ( Anchor is null ) return null; var (i, f) = At( seconds ); return Matrix4x4.Lerp( Anchor[i], Anchor[i + 1], f ); }

	/// <summary>
	/// Where it was when the clip was taken, in metres, and which way the body looked, in radians: what counts where it was taken against
	/// something, a wall or somebody else. Only known of clips that went through <see cref="Align"/>.
	/// </summary>
	public Vector3 Place; public float Faces;
	/// <summary>The wall it was taken against stands across Z here.</summary>
	public float Wall;

	public float Duration => (Frames.Length - 1) / FrameRate;

	/// <summary>From when on the game leaves it for what comes next (Ai_EndBranch, CL_LocoEnd and others). Its end, if nothing is marked.</summary>
	public float Leaves { get { float first = Duration; foreach ( var m in Moments ) if ( m.Name == "Leave" && m.At > 0.2f ) first = MathF.Min( first, m.At ); return first; } }

	static readonly string[] Steadies = { "_Idle", "_Idle_V2", "_Patrol_Idle_1", "_Patrol_Idle_2", "_Patrol_Idle_3", "_Combat_Run_Fwd", "_Combat_Jog_Fwd", "_Combat_Run_Bwd", "_Combat_Walk_Fwd", "_Combat_Walk_Bwd", "_Patrol_Walk_Fwd" };
	/// <summary>It goes round and round. Everything else is played once, and holds its last pose for so many seconds more while it fades out: s&amp;box
	/// begins it anew otherwise, and for a moment the body was seen in its first pose again (found 2026-12-17 on a gun that twitched).</summary>
	public bool Steady => Steadies.Any( Name.EndsWith ); public const float Holds = 0.4f;
	/// <summary>Metres a second on average over the ground.</summary>
	public float Speed => Duration <= 0 ? 0 : Distance( Way.Length - 1 ) / Duration;
	float Distance( int to ) { float sum = 0; for ( int i = 1; i <= to; i++ ) sum += Vector3.Distance( Way[i], Way[i - 1] ); return sum; }

	public Vector3 WayAt( float seconds ) { var (i, f) = At( seconds ); return Vector3.Lerp( Way[i], Way[i + 1], f ); }
	public float TurnAt( float seconds ) { var (i, f) = At( seconds ); return Turn[i] + (Turn[i + 1] - Turn[i]) * f; }
	/// <summary>How fast it goes at a moment, metres a second.</summary>
	public float SpeedAt( float seconds ) { var (i, _) = At( seconds ); return Vector3.Distance( Way[i + 1], Way[i] ) * FrameRate; }
	(int, float) At( float seconds ) { float f = Math.Clamp( seconds * FrameRate, 0, Frames.Length - 1.001f ); return ((int)f, f - (int)f); }

	/// <summary>
	/// What a sequence makes of its clips: each piece from its moment on until the next one begins, at its speed. The game fades
	/// from one into the next where they overlap, and so does this. Null when one of the clips is missing.
	/// </summary>
	public static MotionClip Join( string name, IReadOnlyList<ClipCut> pieces, Func<string, MotionClip> clip )
	{
		var order = pieces.OrderBy( p => p.At ).ToList(); var takes = order.Select( p => clip( p.Clip ) ).ToList(); if ( takes.Count == 0 || takes.Any( t => t is null ) ) return null;
		Matrix4x4[] Pose( int piece, float t ) { var (p, take) = (order[piece], takes[piece]); return take.Frames[Math.Clamp( (int)MathF.Round( MathF.Min( p.From + t * p.Scale, p.To ) ), 0, take.Frames.Length - 1 )]; }
		var frames = new List<Matrix4x4[]>(); var way = new List<Vector3>(); var turn = new List<float>(); var lift = new List<float>(); var soFar = Vector3.Zero; float turned = 0, risen = 0;
		for ( int i = 0; i < order.Count; i++ )
		{
			var (p, take) = (order[i], takes[i]); float length = (p.To - p.From) / p.Scale; if ( i + 1 < order.Count ) length = MathF.Min( length, MathF.Max( order[i + 1].At - p.At, 0 ) );
			float rate = take.FrameRate, first = p.From / rate; var back = Matrix4x4.CreateRotationY( -take.TurnAt( first ) ); var start = take.WayAt( first );
			for ( float t = 0; t <= length + 0.01f; t++ )
			{
				float at = MathF.Min( p.From + t * p.Scale, p.To ) / rate;
				if ( frames.Count > 0 && t == 0 ) continue;     // the piece before ends where this one begins
				// what is left of the piece before fades out meanwhile
				var pose = Pose( i, t ); if ( i > 0 && (order[i - 1].To - order[i - 1].From) / order[i - 1].Scale - (p.At - order[i - 1].At) is var over && t < over ) pose = Between( Pose( i - 1, p.At - order[i - 1].At + t ), pose, t / over );
				frames.Add( pose ); way.Add( soFar + Vector3.Transform( take.WayAt( at ) - start, back * Matrix4x4.CreateRotationY( turned ) ) ); turn.Add( turned + take.TurnAt( at ) - take.TurnAt( first ) ); lift.Add( risen + take.LiftAt( at ) - take.LiftAt( first ) );
			}
			if ( way.Count > 0 ) (soFar, turned, risen) = (way[^1], turn[^1], lift[^1]);
		}
		float begins = order[0].From / takes[0].FrameRate; var stood = takes[0].Place + Vector3.Transform( takes[0].WayAt( begins ), Matrix4x4.CreateRotationY( takes[0].Faces ) );
		return frames.Count < 2 ? null : new() { Place = stood, Faces = takes[0].Faces + takes[0].TurnAt( begins ), Wall = takes[0].Wall, Face = takes.Count == 1 ? takes[0].Face : null, Name = name, FrameRate = takes[0].FrameRate, Frames = frames.ToArray(), Way = way.ToArray(), Turn = turn.ToArray(), Lift = takes.Any( t => t.Lift is not null ) ? lift.ToArray() : null };
	}

	/// <summary>
	/// The root lies a quarter turn to the right of where a body looks. About every seventh clip was taken with it lying otherwise, by a quarter, a
	/// half, or some way between: those are turned round, with the way they go, or a body stands askew in them (found 2026-12-17 on a gunman who
	/// turned to his right and looked to his left).
	/// </summary>
	public void FaceAhead( Skeleton s )
	{
		int left = Array.IndexOf( s.Bones, "LeftUpLeg" ), right = Array.IndexOf( s.Bones, "RightUpLeg" ), root = Array.IndexOf( s.Bones, "AITrajectory" ); if ( left < 0 || right < 0 || root < 0 ) return;
		var ahead = Vector3.TransformNormal( Vector3.UnitZ, Frames[0][root] ); float askew = MathF.IEEERemainder( MathF.Atan2( ahead.X, ahead.Z ) + MathF.PI / 2, MathF.Tau ); if ( MathF.Abs( askew ) < 0.14f ) return;
		// two are there for the legs or the trunk alone, and lie right as they are
		var pose = s.ToModel( Frames[0] ); var looks = Vector3.Cross( Vector3.UnitY, pose[right].Translation - pose[left].Translation ); if ( MathF.Abs( MathF.Atan2( looks.X, looks.Z ) ) < 0.35f && MathF.Abs( askew ) > 1.2f && MathF.Abs( Turn[^1] ) < 0.1f ) return;
		var round = Matrix4x4.CreateRotationY( -askew );
		for ( int f = 0; f < Frames.Length; f++ ) { var at = Frames[f][root]; Frames[f][root] = (at with { Translation = Vector3.Zero }) * round with { Translation = at.Translation }; Way[f] = Vector3.Transform( Way[f], round ); }
		if ( Anchor is not null ) for ( int f = 0; f < Anchor.Length; f++ ) Anchor[f] *= round;
	}

	/// <summary>
	/// Turns a clip taken in some direction so that the body looks ahead at its start, and keeps where and how it stood. The root is what
	/// tells: it lies a quarter turn to the right of where the body looks.
	/// </summary>
	public void Align( Skeleton s )
	{
		int root = Array.IndexOf( s.Bones, "AITrajectory" ); if ( root < 0 ) return; var ahead = Vector3.TransformNormal( Vector3.UnitZ, Frames[0][root] );
		Faces = MathF.IEEERemainder( MathF.Atan2( ahead.X, ahead.Z ) + MathF.PI / 2, MathF.Tau ); var round = Matrix4x4.CreateRotationY( -Faces );
		for ( int f = 0; f < Frames.Length; f++ ) { var at = Frames[f][root]; Frames[f][root] = (at with { Translation = Vector3.Zero }) * round with { Translation = at.Translation }; Way[f] = Vector3.Transform( Way[f], round ); }
		// as far as any of it gets, the wall is just behind
		var body = new[] { "Hips", "Spine2", "Head", "LeftHand", "RightHand", "LeftArm", "RightArm", "LeftFoot", "RightFoot" }.Select( b => Array.IndexOf( s.Bones, b ) ).Where( i => i >= 0 ).ToArray(); Wall = float.MaxValue;
		for ( int f = 0; f < Frames.Length; f++ ) { var pose = s.ToModel( Frames[f] ); var out1 = Matrix4x4.CreateRotationY( Turn[f] ); foreach ( int b in body ) Wall = MathF.Min( Wall, Place.Z + Vector3.Transform( Way[f] + Vector3.Transform( pose[b].Translation, out1 ), Matrix4x4.CreateRotationY( Faces ) ).Z ); }
		Wall -= 0.04f;
	}

	/// <summary>The rest of it from a moment on, as a clip of its own.</summary>
	public MotionClip From( float seconds )
	{
		int first = (int)MathF.Round( seconds * FrameRate ); if ( first <= 0 || first >= Frames.Length - 2 ) return this; float gone = first / FrameRate; var back = Matrix4x4.CreateRotationY( -Turn[first] );
		return new() { Name = Name, FrameRate = FrameRate, Face = Face, Frames = Frames[first..], Way = Way[first..].Select( w => Vector3.Transform( w - Way[first], back ) ).ToArray(), Turn = Turn[first..].Select( t => t - Turn[first] ).ToArray(), Anchor = Anchor?[first..], Lift = Lift?[first..].Select( l => l - Lift[first] ).ToArray(),
			Moments = Moments.Select( m => m.Later( -gone ) ).Where( m => m.At > -0.02f ).ToList(), Place = Place + Vector3.Transform( Way[first], Matrix4x4.CreateRotationY( Faces ) ), Faces = Faces + Turn[first], Wall = Wall };
	}

	/// <summary>Which way it sets off, in radians from where the body looks at its start, to its left positive.</summary>
	public float SetsOff { get { var w = WayAt( MathF.Min( 0.35f, Duration ) ); return MathF.Atan2( w.X, w.Z ); } }

	/// <summary>
	/// An idle of still poses (ANT's IdleController): the poses of a pose library (one a frame) in random order, each held between the
	/// shortest and the longest time and blended into the next, round and back to the first, with an additive clip laid over them (what
	/// it changes from its own first frame, each bone in its own space). Ours: six poses a round, their order, the additive simply looped.
	/// </summary>
	public static MotionClip Postures( string name, MotionClip poses, MotionClip additive, float holdMin, float holdMax, float blend, Random random, int count = 6 )
	{
		int n = poses?.Frames.Length ?? 0; if ( n == 0 ) return null; float rate = poses.FrameRate > 0 ? poses.FrameRate : 30;
		var order = Enumerable.Range( 0, count ).Select( _ => random.Next( n ) ).ToList(); var frames = new List<Matrix4x4[]>();
		for ( int k = 0; k < order.Count; k++ )
		{
			var from = poses.Frames[order[(k + order.Count - 1) % order.Count]]; var to = poses.Frames[order[k]];
			int blends = Math.Max( 1, (int)MathF.Round( blend * rate ) ), holds = Math.Max( 1, (int)MathF.Round( (holdMin + random.NextSingle() * MathF.Max( 0, holdMax - holdMin )) * rate ) );
			for ( int f = 1; f <= blends; f++ ) frames.Add( Between( from, to, f / (float)blends ) );
			for ( int f = 0; f < holds; f++ ) frames.Add( to );
		}
		if ( additive is { Frames.Length: > 1 } )
		{
			var first = additive.Frames[0];
			for ( int f = 0; f < frames.Count; f++ ) frames[f] = Added( frames[f], first, additive.Frames[f % additive.Frames.Length] );
		}
		return new MotionClip { Name = name, FrameRate = rate, Frames = frames.ToArray(), Way = new Vector3[frames.Count], Turn = new float[frames.Count] };
	}

	/// <summary>A pose with what an additive does from its reference to now: turned by the change in each bone's own space, moved by the shift.</summary>
	static Matrix4x4[] Added( Matrix4x4[] pose, Matrix4x4[] reference, Matrix4x4[] now )
	{
		var made = new Matrix4x4[pose.Length];
		for ( int b = 0; b < pose.Length; b++ )
		{
			if ( b >= reference.Length || b >= now.Length || !Matrix4x4.Decompose( pose[b], out _, out var q, out var t ) || !Matrix4x4.Decompose( reference[b], out _, out var qr, out var tr ) || !Matrix4x4.Decompose( now[b], out _, out var qn, out var tn ) ) { made[b] = pose[b]; continue; }
			var turned = Quaternion.Normalize( q * (Quaternion.Inverse( qr ) * qn ) );
			made[b] = Matrix4x4.CreateFromQuaternion( turned ); made[b].Translation = t + (tn - tr);
		}
		return made;
	}

	static Matrix4x4[] Between( Matrix4x4[] a, Matrix4x4[] b, float share )
	{
		var pose = new Matrix4x4[a.Length];
		for ( int i = 0; i < pose.Length; i++ ) { pose[i] = Matrix4x4.CreateFromQuaternion( Quaternion.Slerp( Quaternion.CreateFromRotationMatrix( a[i] ), Quaternion.CreateFromRotationMatrix( b[i] ), share ) ); pose[i].Translation = Vector3.Lerp( a[i].Translation, b[i].Translation, share ); }
		return pose;
	}

	/// <summary>What happens during it, in order.</summary>
	public List<ClipMoment> Moments = new();
	/// <summary>A baton's blow counts from here to there, in seconds (Query.MeleeHit), and reaches so far from the body's place over the ground.</summary>
	public float Strike, StrikeEnd, Reach;
	/// <summary>Between these it turns to whom the blow is for, and no more after.</summary>
	public float AimFrom, AimTo;

	public void FindStrike( Skeleton s, float length )
	{
		// with nothing in the hand it is a fist or a foot, whichever is farther out
		var with = (length > 0 ? new[] { "Wep_Root" } : new[] { "LeftHand", "RightHand", "LeftFoot", "RightFoot" }).Select( b => Array.IndexOf( s.Bones, b ) ).Where( b => b >= 0 ).ToArray(); if ( with.Length == 0 ) return;
		foreach ( var hit in Moments.Where( m => m.Name == "Query.MeleeHit" ) )
		{
			float from = hit.At, to = hit.At + MathF.Max( hit.For, 0.05f ), reach = 0; var warp = Moments.LastOrDefault( m => m.Name == "Warp" && m.At < from );
			for ( int f = (int)(from * FrameRate); f <= to * FrameRate && f < Frames.Length; f++ ) { var pose = s.ToModel( Frames[f] ); foreach ( int b in with ) { var tip = Vector3.Transform( Vector3.UnitZ * length, pose[b] ); reach = MathF.Max( reach, MathF.Sqrt( tip.X * tip.X + tip.Z * tip.Z ) + (length > 0 ? 0 : 0.08f) ); } }
			Swings.Add( new( from, to, warp?.At ?? (Swings.Count > 0 ? Swings[^1].To : 0), warp is null ? from : warp.At + warp.For, reach ) );
		}
		if ( Swings.Count > 0 ) (Strike, StrikeEnd, AimFrom, AimTo, Reach) = Swings[0];
	}

	/// <summary>One blow in it: from when to when it counts, between which it turns to whom it is for, and how far it reaches.</summary>
	public readonly record struct Swing( float From, float To, float AimFrom, float AimTo, float Reach );
	/// <summary>All the blows in it, one after the other; a Sentinel has some with three.</summary>
	public readonly List<Swing> Swings = new();

	/// <summary>When which foot comes down, seen from the pose: it has been up, and is as low as it gets.</summary>
	public void FindSteps( Skeleton s )
	{
		foreach ( var (bone, name) in new[] { ("LeftToeBase", "FootPlantLeft"), ("RightToeBase", "FootPlantRight") } )
		{
			int foot = Array.IndexOf( s.Bones, bone ); if ( foot < 0 ) return; var high = Frames.Select( f => s.ToModel( f )[foot].Translation.Y ).ToArray(); float low = high.Min(); bool up = high[0] > low + 0.05f;
			for ( int f = 1; f < high.Length; f++ ) { if ( high[f] > low + 0.05f ) up = true; else if ( up && high[f] < low + 0.02f ) { up = false; Moments.Add( new() { Name = name, At = f / FrameRate } ); } }
		}
		Moments.Sort( ( a, b ) => a.At.CompareTo( b.At ) );
	}

	/// <summary>
	/// The baton, drawn. Its mesh has rod and tip lying apart, for its own animations to slide them out of the grip. How far they come out is
	/// how BatonIdleDeployWeapon has it once they stand still: 0.262 m, and the tip another 0.143, each still a little way inside the one
	/// before. Sideways they belong on the grip's middle; the clip has them 5 cm off it, for which there is no explanation yet.
	/// </summary>
	public static MotionClip Drawn( Skeleton baton ) => Baton( baton, 0.262f, 0.143f );
	/// <summary>And closed, as it is until a fight begins (the same clip's beginning): both rods are in the grip.</summary>
	public static MotionClip Closed( Skeleton baton ) => Baton( baton, 0.096f, -0.024f );

	static MotionClip Baton( Skeleton baton, float out1, float out2 )
	{
		int rod = Array.IndexOf( baton.Bones, "Wep_Belt1" ), tip = Array.IndexOf( baton.Bones, "Wep_Belt2" ); if ( rod < 0 || tip < 0 ) return null;
		var pose = baton.Local.ToArray(); pose[rod].Translation = new( -0.003f, 0, out1 ); pose[tip].Translation = new( 0.001f, 0, out2 );
		return new() { Name = "Drawn", FrameRate = 30, Frames = [pose, pose], Way = new Vector3[2], Turn = new float[2] };
	}

	/// <summary>The expressions that came with it: those of somebody who speaks.</summary>
	public FaceTake Face;

	/// <summary>
	/// Puts a face on it. Those the body clips have are mostly the one the head was modelled with, and differ from clip to clip; the game
	/// lays its face clips over them (NPC_FaceLayer). One expression plays once, the next goes on and on behind it.
	/// </summary>
	public void Wear( FacePoses.Fitted head, FaceTake first, FaceTake then = null )
	{
		if ( head is null || first is null ) return; var frames = new Matrix4x4[Frames.Length][]; const int Round = 8;
		float[] Pulls( int f ) { float t = f / FrameRate; return then is null ? first.At( t, true ) : t < first.Duration ? first.At( t, false ) : then.At( t - first.Duration, true ); }
		for ( int f = 0; f < frames.Length; f++ )
		{
			var pulls = Pulls( f ); int left = frames.Length - 1 - f;
			// what plays over and over ends where it began
			if ( then is null && left < Round && frames.Length > Round * 2 ) { var start = Pulls( 0 ); float share = 1 - left / (float)Round; pulls = pulls.Select( ( p, i ) => p + (start[i] - p) * share ).ToArray(); }
			frames[f] = Frames[f].ToArray(); head.Put( frames[f], pulls );
		}
		Frames = frames;
	}

	/// <summary>The same with another face on, for a model; the rest of it stays as it is, for all who move by it.</summary>
	public MotionClip Wearing( FacePoses.Fitted head, FaceTake first, FaceTake then = null ) { var c = new MotionClip { Name = Name, FrameRate = FrameRate, Frames = Frames, Way = Way, Turn = Turn, Anchor = Anchor, Lift = Lift }; c.Wear( head, first, then ); return c; }

	/// <summary>Null when the clip cannot be read or does not fit the skeleton.</summary>
	public static MotionClip Read( AntPackage package, string name, string rig, Skeleton s, bool anchored = false )
	{
		if ( AntClip.Read( package, name, rig ) is not { Frames: > 1 } clip ) return null;
		int root = Array.IndexOf( s.Bones, "AITrajectory" ); if ( root < 0 ) return null; int connect = anchored ? Array.IndexOf( s.Bones, "Connect" ) : -1;
		var made = new MotionClip { Face = FaceTake.Of( clip ), Name = name, FrameRate = clip.FrameRate, Frames = new Matrix4x4[clip.Frames][], Way = new Vector3[clip.Frames], Turn = new float[clip.Frames], Lift = new float[clip.Frames] };
		Matrix4x4 first = default, back = default; float before = 0;
		for ( int f = 0; f < clip.Frames; f++ )
		{
			var pose = made.Frames[f] = clip.Pose( s, f ); var at = pose[root];
			if ( f == 0 ) { first = at; made.Place = at.Translation with { Y = 0 }; Matrix4x4.Invert( first with { Translation = Vector3.Zero }, out back ); }
			// the turn since the start, about the vertical, without jumping by a whole one
			var since = back * (at with { Translation = Vector3.Zero }); float turn = MathF.Atan2( since.M31, since.M33 );
			while ( turn - before > MathF.PI ) turn -= MathF.Tau; while ( turn - before < -MathF.PI ) turn += MathF.Tau;
			made.Turn[f] = before = turn; made.Way[f] = (at.Translation - first.Translation) with { Y = 0 }; made.Lift[f] = at.Translation.Y - first.Translation.Y;
			pose[root] = first with { Translation = s.Local[root].Translation };
			if ( connect >= 0 ) { var m = pose[connect]; for ( int b = s.Parents[connect]; b >= 0; b = s.Parents[b] ) m *= pose[b]; (made.Anchor ??= new Matrix4x4[clip.Frames])[f] = m; }
		}
		var feet = clip.Numbers.Where( kv => kv.Key.EndsWith( ".vel" ) || kv.Key.EndsWith( ".height" ) ).ToDictionary( kv => kv.Key, kv => kv.Value );
		if ( feet.Count > 0 ) made.Numbers = feet;
		return made;
	}
}
