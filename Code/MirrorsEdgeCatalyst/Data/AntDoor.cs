using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;
using Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// The game's doors as its animation data has them (the actor "Door", its flow Door.Master; reference/doors/DOOR_MAP.md): what a door may be
/// made to do (DoorDatabase: opened, barged or kicked, from either side), what it does when it is told to shut (DoorForceCloseDatabase), and
/// each of those as the leaf's turn and the handle's, a tick at a time. A door move is a pair (<see cref="AntPair"/>) with the door as its
/// master, so Faith's half comes with it.
/// </summary>
public sealed class AntDoor
{
	/// <summary>The rig and the skeleton of the door's clips.</summary>
	public const string Rig = "PropsCommon", SkeletonName = "propscommon_ske";
	/// <summary>Prop.Interaction.Type (kernel a0350800): the use button 1, the barge button 2, the two attacks 3 and 4.</summary>
	public const int Use = 1, Barge = 2, AttackHeavy = 3, AttackLight = 4;

	/// <summary>One thing a door does.</summary>
	public sealed class Move
	{
		public string Name;
		/// <summary>The pair it is the master's half of; null: the door does it alone (shutting).</summary>
		public AntPair Pair;
		/// <summary>The leaf's turn from where it hangs shut and the handle's from where it rests, degrees, a tick at a time (counter-clockwise from above, and seen from behind the door).</summary>
		public float[] Leaf, Handle;
		/// <summary>The tick its node is left at (EndBranch), and its length.</summary>
		public float Ends, Length;
		/// <summary>Door.OpenedState as its tag leaves it (0 opened by the right-hinged approach, 1 by the left-hinged one); -1 it says nothing.</summary>
		public int Opened = -1;
		/// <summary>The first tick anything of it moves at, and the leaf.</summary>
		public float Stirs, Swings;
		/// <summary>What sounds at it, by the slave's half's impact tags: characters/faithcharacter wires those to sounds of their own (a patch and the event it is told).</summary>
		public readonly List<(float Tick, string Patch, uint Event)> Sounds = new();
		static float At( float[] all, float tick ) { if ( all.Length == 0 ) return 0; float t = Math.Clamp( tick, 0, all.Length - 1 ); int i = (int)t; return i + 1 < all.Length ? all[i] + (all[i + 1] - all[i]) * (t - i) : all[i]; }
		public float LeafAt( float tick ) => At( Leaf, tick );
	}

	AntChoices opens, shuts;
	/// <summary>By name: the pairs' and the shutting sequences'.</summary>
	public readonly Dictionary<string, Move> Moves = new();
	/// <summary>Where the handle turns, in the shut door's space (metres, s&amp;box axes: the leaf lies along -y).</summary>
	public Vector3 Pivot;

	/// <summary>
	/// DoorDatabase's row. Prop.ApproachAngle is the angle between the door and whoever comes, against the leaf's line: the table asks for its
	/// sign alone (-1..0 right-hinged, 0..1 left-hinged), so the middle of each half stands for it here.
	/// </summary>
	public Move Opens( bool left, int button, int type ) =>
		opens?.PickGame( n => n switch { "Door.ApproachAngle" or "Prop.ApproachAngle" => left ? 0.5f : -0.5f, "Door.Type" => type, "Prop.Interaction.Type" => button, _ => 0 } ) is { } name ? Moves.GetValueOrDefault( name ) : null;

	/// <summary>DoorForceCloseDatabase's row for how it was opened.</summary>
	public Move Shuts( int opened ) => shuts?.PickGame( n => n is "Door.Type" or "Door.OpenedState" ? opened : 0 ) is { } name ? Moves.GetValueOrDefault( name ) : null;

	public static AntDoor Read( FrostbiteFileSystem fs, AntPackage p, Func<string, string, AntClip> clips, Skeleton skeleton )
	{
		var door = new AntDoor { opens = AntChoices.Read( p, "DoorDatabase" ), shuts = AntChoices.Read( p, "DoorForceCloseDatabase" ) };
		if ( door.opens is null || skeleton is null ) return null;
		int joint = Array.IndexOf( skeleton.Bones, "PropJointHir2" ), leaf = Array.IndexOf( skeleton.Bones, "PropJoint1" ); if ( joint < 0 || leaf < 0 ) return null;
		var sounds = ImpactSounds( fs );
		AntClip Clip( string n ) => clips( n, Rig );
		foreach ( var g in door.opens.RowAssets.Distinct() )
		{
			var ci = p.Find( g ); if ( AntPair.Read( p, ci, clips, Rig ) is not { } pair ) continue;
			var master = p.Find( ci.Guid( "MasterControllerAsset" ) ); var move = Made( p, master, pair.Name, Clip, skeleton, leaf, joint ); if ( move is null ) continue;
			move.Pair = pair; for ( int t = 0; t < move.Leaf.Length && t < pair.MasterPath.Length; t++ ) move.Leaf[t] = Wrap( pair.MasterPath[t].Facing );
			Mark( move );
			foreach ( var t in AntSequences.TagsOf( p, p.Find( ci.Guids( "SlaveControllerAsset" )[0] ) ) )
				if ( t.Type == "MovementImpactTagAsset" && t.Tag.Int( "TriggerSound" ) != 0 && sounds.TryGetValue( t.Tag.Int( "ImpactId" ), out var s ) ) move.Sounds.Add( (t.At, s.Patch, s.Event) );
			door.Moves[pair.Name] = move;
			if ( door.Pivot == Vector3.Zero && pair.Name.Contains( "Left" ) && AntSequences.ActorCuts( p, master, pair.Name ).FirstOrDefault() is { } cut && Clip( cut.Clip ) is { } first ) door.Pivot = Place( skeleton, first, joint );
		}
		foreach ( var row in door.shuts?.Rows ?? new() )
		{
			var s = p.Find( "SequenceContainerAsset", row.Sequence ); if ( !s.Valid || p.Find( s.Guids( "ActorAssets" ).FirstOrDefault() ) is not { Valid: true } actor ) continue;
			var move = Made( p, actor, row.Sequence, Clip, skeleton, leaf, joint ); if ( move is null ) continue;
			Mark( move ); door.Moves[row.Sequence] = move;
		}
		return door;
	}

	static float Wrap( float a ) { a %= 360; return a > 180 ? a - 360 : a <= -180 ? a + 360 : a; }

	/// <summary>The door's half of a sequence: the turn of its trajectory, which the leaf is, and of its handle's joint.</summary>
	static Move Made( AntPackage p, AntPackage.Item actor, string name, Func<string, AntClip> clips, Skeleton skeleton, int leaf, int joint )
	{
		var cuts = AntSequences.ActorCuts( p, actor, name ); if ( cuts.Count == 0 ) return null; float length = actor.Float( "Length" ); int n = Math.Max( 2, (int)MathF.Ceiling( length ) + 1 );
		var move = new Move { Name = name, Length = length, Ends = length, Leaf = new float[n], Handle = new float[n] };
		for ( int t = 0; t < n; t++ )
		{
			if ( AntSequences.TrajectoryAt( cuts, t, clips ) is { } at ) move.Leaf[t] = Wrap( at.Yaw + 90 );
			var cut = cuts.Where( c => c.At * 2 <= t + 0.01f ).OrderBy( c => c.At ).LastOrDefault(); if ( cut is null || clips( cut.Clip ) is not { } clip || !clip.Rotations.TryGetValue( skeleton.Bones[joint], out var turns ) ) continue;
			var q = Quaternion.Conjugate( turns[0] ) * turns[Math.Clamp( (int)MathF.Round( Math.Clamp( cut.From + (t / 2f - cut.At) * cut.Scale, cut.From, cut.To ) ), 0, turns.Length - 1 )];
			move.Handle[t] = Wrap( 2 * MathF.Atan2( q.Z, q.W ) * 180 / MathF.PI );   // about the clip's Z, s&box's x
		}
		foreach ( var t in AntSequences.TagsOf( p, actor ) )
		{
			if ( t.Type.EndsWith( "BranchOutPointTag" ) && t.Branch == "EndBranch" ) move.Ends = MathF.Min( move.Ends, t.At );
			else if ( t.Type == "IntegerGameStateTag" && p.Find( t.Tag.Base.Guid( "ValueAsset" ) ) is { Valid: true } v && v.String( "__name" ) == "Door.OpenedState" ) move.Opened = t.Tag.Int( "Value" );
		}
		return move;
	}

	/// <summary>When it begins to move: a degree of the leaf's, two of the handle's.</summary>
	static void Mark( Move move )
	{
		float First( float[] all, float by ) { for ( int t = 1; t < all.Length; t++ ) if ( MathF.Abs( Wrap( all[t] - all[0] ) ) >= by ) return t - 1; return 0; }
		move.Swings = First( move.Leaf, 1 ); float handle = First( move.Handle, 2 ); move.Stirs = handle > 0 ? MathF.Min( handle, move.Swings ) : move.Swings;
	}

	/// <summary>A joint's place in the first frame of a clip, s&amp;box axes, metres.</summary>
	static Vector3 Place( Skeleton sk, AntClip c, int joint )
	{
		var at = Matrix4x4.Identity;
		for ( int i = joint; i >= 0; i = sk.Parents[i] )
		{
			Matrix4x4.Decompose( sk.Local[i], out _, out var q, out var t ); string bone = sk.Bones[i];
			if ( c.Defaults.Turns.TryGetValue( bone, out var dq ) ) q = dq; if ( c.Defaults.Moves.TryGetValue( bone, out var dt ) ) t = dt;
			if ( c.Rotations.TryGetValue( bone, out var rs ) ) q = rs[0]; if ( c.Translations.TryGetValue( bone, out var ts ) ) t = ts[0];
			var m = Matrix4x4.CreateFromQuaternion( q ); m.Translation = t; at *= m;
		}
		return new( at.M43, at.M41, at.M42 );
	}

	/// <summary>
	/// characters/faithcharacter: the PamMovementImpactSound impacts wired straight to a sound entity (the doors': DoorOpen, DoorBarge, DoorKick), by
	/// ImpactId. What goes into faith_movement_audio instead is her own sounds' affair (CatalystFaith.Sounds.cs).
	/// </summary>
	static Dictionary<int, (string Patch, uint Event)> ImpactSounds( FrostbiteFileSystem fs )
	{
		var map = new Dictionary<int, (string, uint)>(); if ( fs.ReadEbx( "characters/faithcharacter" ) is not { Root: { } root } p ) return map;
		static int Id( object v ) => v is EbxObject o ? Id( o["Id"] ) : v is null ? 0 : unchecked( (int)Convert.ToInt64( v ) );
		var events = root.List( "EventConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), Out: Id( c["SourceEvent"] ), To: p.Resolve( c["Target"] ), In: Id( c["TargetEvent"] )) ).Where( c => c.From?.Type == "PamMovementImpactSoundEntityData" && c.To?.Type == "SoundEntityData" ).ToList();
		foreach ( var e in events.Select( c => c.From ).Distinct() )
			foreach ( var d in e.List( "SoundDatas" ).OfType<EbxObject>() )
				if ( events.FirstOrDefault( c => c.From == e && c.Out == Id( d["EventHash"] ) ) is { To: { } sound } wired && sound["Sound"] is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var patch ) ) map[Id( d["ImpactId"] )] = (patch, unchecked( (uint)wired.In ));
		return map;
	}
}
