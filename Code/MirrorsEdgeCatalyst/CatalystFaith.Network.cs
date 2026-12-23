using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Movement;
using System.IO;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Her pose to the other players. Only her own machine runs her moves (s&amp;box's controller simulates for its owner), so on everyone else's
/// she stood, with only her look (a client's report 2026-12-23: "only the idle and look around"). Her own machine now sends the finished pose,
/// 20 times a second and unreliably: each bone's turn where it is not as in her model's bind pose, its place where that is not either, her
/// body's place against the controller and its yaw, and whether the s&amp;box body that wears her takes her arms. The others play the latest
/// of these PoseLate late, blended between the two around that moment, through the same last stage as hers (her model, her parts, the body
/// that wears her); when none has come for PoseGone, as before. Ours: s&amp;box plumbing, the game is single-player.
/// </summary>
public sealed partial class CatalystFaithMode
{
	const float PoseEvery = 1f / 20, PoseLate = 0.1f, PoseGone = 1;
	float poseSentAt = -1, poseGotAt = -1, poseClock = float.NaN; Transform[] poseRest, shownModel; Model restOf;
	readonly List<ShownPose> shownPoses = new(); bool poseSaid;

	/// <summary>One pose as her machine sent it: when (its clock), her body against the controller, and every bone's local turn and place.</summary>
	internal sealed class ShownPose { public float At; public Vector3 Offset; public float Yaw; public bool Arms; public Rotation[] Turn; public Vector3[] Place; }

	/// <summary>Her bones on her model (boneOf), and the arrays the pose is made in, for the model she has now.</summary>
	void EnsureBones()
	{
		if ( boned == Animated.Model && boneOf is not null ) return;
		int bones = FaithPoses.Bones.Length;
		boned = Animated.Model; boneOf = FaithPoses.Bones.Select( n => boned.Bones.GetBone( n )?.Index ?? -1 ).ToArray();
		camera = Array.IndexOf( FaithPoses.Bones, "CameraJoint" ); model = new Transform[bones]; locals = new Transform[bones];
		pose = new FaithPoseSum( bones ); target = new FaithPoseSum( bones );
	}

	/// <summary>Her model's bind pose per bone of hers (FaithPoses order): what a pose is told against, the same on both sides.</summary>
	Transform[] RestPose()
	{
		if ( poseRest is not null && restOf == Animated.Model ) return poseRest;
		var all = Animated.Model.Bones.AllBones.ToArray(); restOf = Animated.Model; poseRest = new Transform[FaithPoses.Bones.Length];
		for ( int b = 0; b < poseRest.Length; b++ ) poseRest[b] = boneOf[b] >= 0 && boneOf[b] < all.Length ? all[boneOf[b]].LocalTransform : new Transform( Vector3.Zero, Rotation.Identity );
		return poseRest;
	}

	/// <summary>Her own machine, once a pose is shown: that pose to the others, at most every PoseEvery.</summary>
	void SendPose( Transform[] shown, bool arms )
	{
		if ( IsProxy || !Networking.IsActive || !Weapon.IsValid() || !Weapon.GameObject.Network.Active || Time.Now - poseSentAt < PoseEvery ) return;
		poseSentAt = Time.Now;
		Weapon.PoseSent( WritePose( shown, RestPose(), FaithPoses.Parents, Time.Now, Body.WorldPosition - WorldPosition, Body.WorldRotation.Yaw(), arms ) );
	}

	/// <summary>
	/// A pose as bytes: version, bone count, the sender's time, the body's offset and yaw, the arms flag, then a bit per bone for a turn and one
	/// for a place that differ from the bind pose, then those turns (four 16-bit parts, w not negative) and those places (three floats).
	/// </summary>
	internal static byte[] WritePose( Transform[] shown, Transform[] rest, int[] parents, float at, Vector3 offset, float yaw, bool arms )
	{
		int n = shown.Length, maskBytes = (n + 7) / 8; var turned = new byte[maskBytes]; var moved = new byte[maskBytes]; var local = new Transform[n];
		for ( int b = 0; b < n; b++ )
		{
			int up = parents[b]; var l = up >= 0 && up < b ? shown[up].ToLocal( shown[b] ) : shown[b]; local[b] = l;
			Rotation q = l.Rotation, r = rest[b].Rotation;
			if ( MathF.Abs( q.x * r.x + q.y * r.y + q.z * r.z + q.w * r.w ) < 1 - 1e-7f ) turned[b >> 3] |= (byte)(1 << (b & 7));
			if ( (l.Position - rest[b].Position).LengthSquared > 1e-4f ) moved[b >> 3] |= (byte)(1 << (b & 7));
		}
		using var stream = new MemoryStream(); using var w = new BinaryWriter( stream );
		w.Write( (byte)1 ); w.Write( (ushort)n ); w.Write( at ); w.Write( offset.x ); w.Write( offset.y ); w.Write( offset.z ); w.Write( yaw ); w.Write( arms );
		w.Write( turned ); w.Write( moved );
		static short Part( float v ) => (short)MathF.Round( Math.Clamp( v, -1f, 1f ) * 32767f );
		for ( int b = 0; b < n; b++ )
		{
			if ( (turned[b >> 3] & (1 << (b & 7))) == 0 ) continue;
			var q = local[b].Rotation; float s = q.w < 0 ? -1 : 1;
			w.Write( Part( q.x * s ) ); w.Write( Part( q.y * s ) ); w.Write( Part( q.z * s ) ); w.Write( Part( q.w * s ) );
		}
		for ( int b = 0; b < n; b++ )
		{
			if ( (moved[b >> 3] & (1 << (b & 7))) == 0 ) continue;
			var p = local[b].Position; w.Write( p.x ); w.Write( p.y ); w.Write( p.z );
		}
		w.Flush(); return stream.ToArray();
	}

	/// <summary>The bytes back to a pose, bones not sent at their bind pose; null when they are not a pose of this skeleton.</summary>
	internal static ShownPose ReadPose( byte[] data, Transform[] rest )
	{
		using var stream = new MemoryStream( data ); using var r = new BinaryReader( stream );
		if ( r.ReadByte() != 1 ) return null; int n = r.ReadUInt16(); if ( n != rest.Length ) return null;
		var p = new ShownPose { At = r.ReadSingle(), Offset = new Vector3( r.ReadSingle(), r.ReadSingle(), r.ReadSingle() ), Yaw = r.ReadSingle(), Arms = r.ReadBoolean(), Turn = new Rotation[n], Place = new Vector3[n] };
		int maskBytes = (n + 7) / 8; var turned = r.ReadBytes( maskBytes ); var moved = r.ReadBytes( maskBytes );
		for ( int b = 0; b < n; b++ )
		{
			if ( (turned[b >> 3] & (1 << (b & 7))) == 0 ) { p.Turn[b] = rest[b].Rotation; continue; }
			float x = r.ReadInt16() / 32767f, y = r.ReadInt16() / 32767f, z = r.ReadInt16() / 32767f, w = r.ReadInt16() / 32767f, len = MathF.Sqrt( x * x + y * y + z * z + w * w );
			p.Turn[b] = len > 1e-6f ? new Rotation( x / len, y / len, z / len, w / len ) : Rotation.Identity;
		}
		for ( int b = 0; b < n; b++ ) p.Place[b] = (moved[b >> 3] & (1 << (b & 7))) == 0 ? rest[b].Position : new Vector3( r.ReadSingle(), r.ReadSingle(), r.ReadSingle() );
		return p;
	}

	/// <summary>Her pose from her own machine, on everyone else's: kept in time order, the last eight.</summary>
	internal void PoseGot( byte[] data )
	{
		if ( !IsProxy || data is null || !FaithPoses.Ready || FaithPoses.Bones is null || !Animated.IsValid() || Animated.Model is null ) return;
		EnsureBones(); var p = ReadPose( data, RestPose() ); if ( p is null ) return;
		// her clock against ours: settles slowly, jumps when it is far off (a new game, a pause)
		float offset = p.At - Time.Now; poseClock = float.IsNaN( poseClock ) || MathF.Abs( offset - poseClock ) > 1 ? offset : poseClock + (offset - poseClock) * 0.1f;
		poseGotAt = Time.Now;
		if ( !poseSaid ) { poseSaid = true; Log.Info( $"Faith: {GameObject.Name}'s poses arrive from their machine ({data.Length} bytes each)" ); }
		int i = shownPoses.FindIndex( q => q.At > p.At ); if ( i < 0 ) shownPoses.Add( p ); else shownPoses.Insert( i, p );
		while ( shownPoses.Count > 8 ) shownPoses.RemoveAt( 0 );
	}

	/// <summary>Another player's machine: her pose as her own machine sent it, PoseLate late, blended between the two around that moment.</summary>
	void PoseShown()
	{
		var m = Animated.SceneModel; if ( m is null || !m.IsValid() || Animated.Model is null || !FaithPoses.Ready || FaithPoses.Bones is null ) return;
		EnsureBones(); int n = FaithPoses.Bones.Length; var parents = FaithPoses.Parents;
		float at = Time.Now + poseClock - PoseLate;
		ShownPose a = null, z = null;
		foreach ( var q in shownPoses ) { if ( q.At <= at ) a = q; else { z = q; break; } }
		if ( a is null ) { a = z; z = null; }   // all of them later than that: the earliest, held
		if ( a is null || a.Turn.Length != n ) return;
		float t = z is null ? 0 : Math.Clamp( (at - a.At) / MathF.Max( z.At - a.At, 1e-4f ), 0, 1 );
		if ( shownModel is null || shownModel.Length != n ) shownModel = new Transform[n];
		for ( int b = 0; b < n; b++ )
		{
			var l = z is null ? new Transform( a.Place[b], a.Turn[b] ) : new Transform( Vector3.Lerp( a.Place[b], z.Place[b], t ), Rotation.Slerp( a.Turn[b], z.Turn[b], t ) );
			int up = parents[b]; shownModel[b] = up >= 0 && up < b ? shownModel[up].ToWorld( l ) : l;
		}
		Body.WorldPosition = WorldPosition + (z is null ? a.Offset : Vector3.Lerp( a.Offset, z.Offset, t ));
		float yaw = a.Yaw; if ( z is not null ) { float d = ((z.Yaw - a.Yaw) % 360 + 540) % 360 - 180; yaw += d * t; }
		Body.WorldRotation = Rotation.FromYaw( yaw );
		for ( int b = 0; b < n; b++ ) if ( boneOf[b] >= 0 ) m.SetBoneOverride( boneOf[b], shownModel[b] );
		foreach ( var r in Parts )
		{
			if ( !r.IsValid() || r == Animated || !r.Enabled || r.Model is null || r.SceneModel is not { } pm || !pm.IsValid() ) continue;
			if ( !partBones.TryGetValue( r.Model, out var map ) ) partBones[r.Model] = map = FaithPoses.Bones.Select( b => r.Model.Bones.GetBone( b )?.Index ?? -1 ).ToArray();
			for ( int b = 0; b < n; b++ ) if ( map[b] >= 0 ) pm.SetBoneOverride( map[b], shownModel[b] );
		}
		// the s&box body that wears her, in her pose (as in Pose: her bones by her model's numbers, then the citizen's)
		if ( WearsPlayer && worn.IsValid() && worn.Model is { } cm && worn.SceneModel is { } wsm && wsm.IsValid() )
		{
			if ( retarget is null || retarget.Citizen != cm || retarget.Faith != Animated.Model ) retarget = FaithRetarget.Make( Animated.Model, cm );
			if ( retarget is null ) return;
			var byModel = new Transform[Animated.Model.Bones.AllBones.Count()]; for ( int b = 0; b < n; b++ ) if ( boneOf[b] >= 0 && boneOf[b] < byModel.Length ) byModel[boneOf[b]] = shownModel[b];
			retarget.ArmsToHers = (z ?? a).Arms;
			var cit = retarget.Pose( byModel, Animated.WorldTransform, worn.WorldTransform, wornPose ); wornPose = cit;
			for ( int i = 0; i < cit.Length; i++ ) wsm.SetBoneOverride( i, cit[i] );
			WornView( cit, cm );
		}
	}
}
