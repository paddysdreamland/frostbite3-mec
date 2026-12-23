using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// The faces. Catalyst animates them by muscles, not by bones: its face clips hold numbers such as LBrowInUp_01 (AntClip.Numbers), and a
/// library for each kind of head says what each of the 97 muscles does to which bones of it (FacePoseLibraryAsset). A character nobody
/// tells anything has the face it was modelled with, lids and lips drawn apart, which the game never shows (user's note 2026-12-17).
/// </summary>
public sealed class FacePoses
{
	public string Name;
	/// <summary>By muscle, from 0: the bones it turns, and those it shifts, by how much at full strength.</summary>
	public List<(string Bone, Quaternion By)>[] Turns; public List<(string Bone, Vector3 By)>[] Shifts;
	/// <summary>The face without any muscle drawn.</summary>
	public readonly Dictionary<string, Quaternion> RestTurns = new(); public readonly Dictionary<string, Vector3> RestPlaces = new();

	public static IEnumerable<string> All( AntPackage p ) => p.Names( "FacePoseLibraryAsset" );

	public static FacePoses Read( AntPackage p, string name )
	{
		var a = p.Find( "FacePoseLibraryAsset", name ); if ( !a.Valid ) return null; var dofs = p.Find( a.Guid( "FacePoseJointDofsAsset" ) ); if ( !dofs.Valid ) return null;
		var slots = dofs.Guids( "LayoutAssets" ).Select( g => p.Find( g ).Items( "Slots" ).Select( s => s.String( "Name" ) ).ToArray() ).ToArray(); var names = dofs.Items( "DofIndices" ).Select( d => slots[d.Int( "LayoutArrayIndex" )][d.Int( "SlotIndex" )] ).ToArray();
		int scales = a.Int( "ScaleDofCount" ), quats = a.Int( "QuaternionDofCount" ), places = a.Int( "TranslationDofCount" ), poses = a.Int( "FacePoseNumPoses" ); if ( names.Length < scales + quats + places ) return null;
		string Bone( int dof ) => names[dof] is { } n && n.LastIndexOf( '.' ) is > 0 and var dot ? n[..dot] : names[dof];
		var f = new FacePoses { Name = name, Turns = new List<(string, Quaternion)>[poses], Shifts = new List<(string, Vector3)>[poses] };

		float[] Vector( AntPackage.Item from, string field, int parts ) { var v = from.Struct( field ); return Enumerable.Range( 0, parts ).Select( i => v.Float( "xyzw"[i].ToString() ) ).ToArray(); }
		// each number is a share of the range all of the library needs
		List<(int Dof, float[] By)>[] Poses( string kind, int parts )
		{
			var values = a.Ints( $"FacePose{kind}List" ); var which = a.Bytes( $"FacePose{kind}DofIndexList" ); var many = a.Bytes( $"FacePose{kind}PoseOffsetList" ); var low = Vector( a, kind + "Min", parts ); var range = Vector( a, kind + "Diff", parts );
			var all = new List<(int, float[])>[poses]; int at = 0;
			for ( int i = 0; i < poses; i++ ) { all[i] = new(); for ( int n = 0; n < many[i] && at < which.Length; n++, at++ ) { var by = new float[parts]; for ( int k = 0; k < parts; k++ ) by[k] = low[k] + (values[at * parts + k] & 0xFFFF) / 65535f * range[k]; all[i].Add( (which[at], by) ); } }
			return all;
		}
		var turns = Poses( "Quaternion", 4 ); var shifts = Poses( "Translation", 3 );
		for ( int i = 0; i < poses; i++ )
		{
			f.Turns[i] = turns[i].Select( t => (Bone( scales + t.Dof ), Quaternion.Normalize( new( t.By[0], t.By[1], t.By[2], t.By[3] ) )) ).ToList();
			f.Shifts[i] = shifts[i].Select( t => (Bone( scales + quats + t.Dof ), new Vector3( t.By[0], t.By[1], t.By[2] )) ).ToList();
		}

		if ( p.Find( a.Guid( "BindPoseAsset" ) ) is { Valid: true } bind )
		{
			var q = bind.Items( "BindPoseQuaternionList" ); var qi = bind.Bytes( "BindPoseQuaternionIndexList" ); var t = bind.Items( "BindPoseTranslationList" ); var ti = bind.Bytes( "BindPoseTranslationIndexList" );
			for ( int i = 0; i < quats && i < qi.Length; i++ ) f.RestTurns[Bone( scales + i )] = new( q[qi[i]].Float( "x" ), q[qi[i]].Float( "y" ), q[qi[i]].Float( "z" ), q[qi[i]].Float( "w" ) );
			for ( int i = 0; i < places && i < ti.Length; i++ ) f.RestPlaces[Bone( scales + quats + i )] = new( t[ti[i]].Float( "x" ), t[ti[i]].Float( "y" ), t[ti[i]].Float( "z" ) );
		}
		return f;
	}

	/// <summary>The library fitted to a skeleton, so that a face is quickly put together. Null for one without a face: the crowds far off have none.</summary>
	public Fitted On( Skeleton s )
	{
		var bones = RestPlaces.Keys.Union( RestTurns.Keys ).Select( b => (Name: b, At: Array.IndexOf( s.Bones, b )) ).Where( b => b.At >= 0 ).ToList(); if ( bones.Count < 20 ) return null;
		var slot = bones.Select( ( b, i ) => (b.Name, i) ).ToDictionary( b => b.Name, b => b.i );
		return new()
		{
			Bones = bones.Select( b => b.At ).ToArray(), Places = bones.Select( b => RestPlaces.TryGetValue( b.Name, out var t ) ? t : s.Local[b.At].Translation ).ToArray(), Turns = bones.Select( b => RestTurns.TryGetValue( b.Name, out var q ) ? q : Quaternion.CreateFromRotationMatrix( s.Local[b.At] ) ).ToArray(),
			Shift = Shifts.Select( m => m.Where( x => x.By.LengthSquared() > 1e-10f && slot.ContainsKey( x.Bone ) ).Select( x => (slot[x.Bone], x.By) ).ToArray() ).ToArray(),
			Turn = Turns.Select( m => m.Where( x => MathF.Abs( x.By.W ) < 0.99999f && slot.ContainsKey( x.Bone ) ).Select( x => (slot[x.Bone], x.By.W < 0 ? -x.By : x.By) ).ToArray() ).ToArray(),
		};
	}

	public sealed class Fitted
	{
		internal int[] Bones; internal Vector3[] Places; internal Quaternion[] Turns; internal (int Slot, Vector3 By)[][] Shift; internal (int Slot, Quaternion By)[][] Turn;

		/// <summary>
		/// Puts a face on a pose, which is changed: every bone of it from its rest by what each muscle adds. A muscle pulls from 0 to 100;
		/// below that it is its counterpart that does. Without any it is the calm face. Tried out on three heads 2026-12-17.
		/// </summary>
		public void Put( Matrix4x4[] pose, float[] muscles = null )
		{
			var places = Places.ToArray(); var turns = Turns.ToArray();
			for ( int m = 0; muscles is not null && m < Shift.Length && m < muscles.Length; m++ )
			{
				float pull = Math.Clamp( muscles[m] / 100, 0, 1 ); if ( pull < 0.001f ) continue;
				foreach ( var (i, by) in Shift[m] ) places[i] += by * pull;
				foreach ( var (i, by) in Turn[m] ) turns[i] = Quaternion.Normalize( turns[i] * Quaternion.Slerp( Quaternion.Identity, by, pull ) );
			}
			for ( int i = 0; i < Bones.Length; i++ ) { pose[Bones[i]] = Matrix4x4.CreateFromQuaternion( turns[i] ); pose[Bones[i]].Translation = places[i]; }
		}
	}

	/// <summary>Which muscle a number of a face clip is for: LBrowInUp_01 the first.</summary>
	public static int Muscle( string number ) => number.LastIndexOf( '_' ) is > 0 and var at && int.TryParse( number[(at + 1)..], out int n ) && n is >= 1 and <= 97 ? n - 1 : -1;
}

/// <summary>An expression as it goes on, or one held: how strongly each muscle pulls in every frame.</summary>
public sealed class FaceTake
{
	public string Name; public float FrameRate; public float[][] Muscles;

	/// <summary>Null when the clip says nothing about a face.</summary>
	public static FaceTake Of( AntClip clip )
	{
		if ( clip is null ) return null; var pulls = clip.Numbers.Select( n => (Muscle: FacePoses.Muscle( n.Key ), n.Value) ).Where( n => n.Muscle >= 0 ).ToList(); if ( pulls.All( n => n.Value.All( v => MathF.Abs( v ) < 0.5f ) ) ) return null;
		var take = new FaceTake { Name = clip.Name, FrameRate = clip.FrameRate, Muscles = new float[clip.Frames][] };
		for ( int f = 0; f < clip.Frames; f++ ) { var all = take.Muscles[f] = new float[97]; foreach ( var (m, v) in pulls ) all[m] = v[v.Length == 1 ? 0 : f]; }
		return take;
	}
	public float[] At( float seconds, bool over ) { int f = (int)MathF.Round( seconds * FrameRate ); return Muscles[over ? f % Muscles.Length : Math.Min( f, Muscles.Length - 1 )]; }
	public float Duration => Muscles.Length / FrameRate;

	/// <summary>The same with the lids and eyes of another: the game leaves those out of its faces and moves them by themselves (muscles 9 to 22).</summary>
	public FaceTake Eyes( FaceTake of ) => of is null || of == this ? this : new() { Name = Name, FrameRate = FrameRate, Muscles = Muscles.Select( m => { var n = m.ToArray(); Array.Copy( of.Muscles[0], 9, n, 9, 14 ); return n; } ).ToArray() };
}

