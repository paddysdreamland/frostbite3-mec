using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

/// <summary>A stretch of a clip as the game plays it: a clip is often one long take that several sequences cut their part out of.</summary>
public sealed class ClipCut
{
	/// <summary>The sequence that plays it: DieInAirLoopSeq.</summary>
	public string Sequence;
	public string Clip;
	/// <summary>From and to, in the clip's frames.</summary>
	public float From, To;
	/// <summary>When in the sequence it begins, in frames of it.</summary>
	public float At;
	/// <summary>How fast it is played, in clip frames per 30 fps frame of the sequence (2 x the clip's TimeScale x the piece's Scale): the falling
	/// in DieInAir goes at half the speed of the landing.</summary>
	public float Scale = 1;
	/// <summary>Whether the game plays it over and over.</summary>
	public bool Loops;
	/// <summary>Played mirrored: the piece's (SequenceAnimation) Flags bit 1 (every "(Mirror)" sequence's pieces have it, their originals not;
	/// read 2026-12-20). How a mirror is made: Faith's FaithMirror (ANT's rule, traced).</summary>
	public bool Mirror;
	/// <summary>Its blend in (the piece's BlendAsset BlendTime, ticks): JumpFastSeq's second piece starts at 41 while the first plays to 72, its
	/// blend 31 ticks - the overlap; the third starts where the second ends, blend 0 (read 2026-12-21).</summary>
	public float Blend;
}

/// <summary>
/// Which parts of which clips the game plays. A SequenceContainerAsset has an ActorControllerAsset for everybody in it, whose
/// tracks hold pieces of clips with their times, sixty to a second; a LoopingControllerAsset around the sequence repeats it.
/// Found after the user said that DieInAir must have two loop points (2026-12-17): it falls, goes on falling, and lands.
/// </summary>
public static class AntSequences
{
	public static Dictionary<string, List<ClipCut>> Read( AntPackage p )
	{
		var loops = new HashSet<Guid>(); foreach ( var n in p.Names( "LoopingControllerAsset" ) ) loops.Add( p.Find( "LoopingControllerAsset", n ).Guid( "SubjectControllerAsset" ) );
		var all = new Dictionary<string, List<ClipCut>>();
		foreach ( var n in p.Names( "SequenceContainerAsset" ) )
		{
			var sequence = p.Find( "SequenceContainerAsset", n ); bool repeats = loops.Contains( sequence.Guid( "__guid" ) );
			foreach ( var actor in Actors( p, sequence ) )
			{
				foreach ( var cut in Cuts( p, actor, n ) )
				{
					cut.Loops = repeats; if ( !all.TryGetValue( cut.Clip, out var cuts ) ) all[cut.Clip] = cuts = new();
					if ( !cuts.Any( c => c.Sequence == n && c.From == cut.From && c.To == cut.To ) ) cuts.Add( cut );
				}
			}
		}
		foreach ( var cuts in all.Values ) cuts.Sort( ( a, b ) => a.From.CompareTo( b.From ) );
		return all;
	}

	/// <summary>
	/// Those who play in a sequence. Some of the enemies' have nobody but a camera (Loco_LandDeadlyHardLightSeq, Falling_FWD_OffledgeSeq): that
	/// is an actor as well, and then it is the one.
	/// </summary>
	static IEnumerable<AntPackage.Item> Actors( AntPackage p, AntPackage.Item sequence )
	{
		var all = sequence.Guids( "ActorAssets" ).Select( p.Find ).Where( a => a.Valid ).ToList();
		return all.Any( a => a.TypeName == "ActorControllerAsset" ) ? all : all.Where( a => a.TypeName == "CameraControllerAsset" ).Select( a => a.Base ).ToList();
	}

	/// <summary>The pieces of clips one sequence plays, for whoever plays in it (Faith's landings, 2026-12-19).</summary>
	public static List<ClipCut> CutsOf( AntPackage p, string sequence )
	{
		var all = new List<ClipCut>(); var s = p.Find( "SequenceContainerAsset", sequence ); if ( !s.Valid ) return all;
		foreach ( var actor in Actors( p, s ) ) all.AddRange( Cuts( p, actor, sequence ) );
		return all;
	}

	/// <summary>The pieces of clips an actor plays (a pair's halves), named as its sequence.</summary>
	public static List<ClipCut> ActorCuts( AntPackage p, AntPackage.Item actor, string name ) => Cuts( p, actor, name ).ToList();

	/// <summary>A controller's tags: type, branch type (windows), start and length in ticks, the tag itself.</summary>
	public static IEnumerable<(string Type, string Branch, float At, float Lasts, AntPackage.Item Tag)> TagsOf( AntPackage p, AntPackage.Item controller )
	{
		if ( !controller.Valid ) yield break; AntPackage.Item set = default;
		for ( var up = controller; up.Valid && !set.Valid; up = up.Base ) { var g = up.Guid( "TagCollectionSet" ); if ( g != default ) set = p.Find( g ); }
		if ( !set.Valid ) yield break;
		foreach ( var tag in set.Guids( "TagCollectionKeys" ).Select( p.Find ).Where( c => c.Valid ).SelectMany( c => c.Guids( "TagKeys" ) ).Select( p.Find ) )
		{
			if ( !tag.Valid ) continue; float at = 0, lasts = 0; Guid branch = default;
			for ( var up = tag; up.Valid; up = up.Base ) { at += up.Float( "StartLinkOffset" ); lasts += up.Float( "EndLinkOffset" ); if ( branch == default ) branch = up.Guid( "BranchTypeAsset" ); if ( branch == default ) branch = up.Guid( "BranchType" ); }
			yield return (tag.TypeName, p.Find( branch ) is { Valid: true } b ? b.String( "__name" ) : "", at, lasts, tag);
		}
	}

	/// <summary>
	/// Where an actor's trajectory (AITrajectory) is at a tick of its sequence, in the space the pair was made in: s&amp;box metres, and its yaw
	/// (degrees; the trajectory lies a quarter turn right of the facing, so the facing is this + 90). From the piece that plays then.
	/// </summary>
	public static (System.Numerics.Vector3 Position, float Yaw, float BaseYaw)? TrajectoryAt( List<ClipCut> cuts, float tick, Func<string, AntClip> clips )
	{
		if ( cuts.Count == 0 ) return null; var cut = cuts.Where( c => c.At * 2 <= tick + 0.01f ).OrderBy( c => c.At ).LastOrDefault() ?? cuts.OrderBy( c => c.At ).First();
		float frame = Math.Clamp( cut.From + (tick / 2 - cut.At) * cut.Scale, cut.From, cut.To );
		if ( clips( cut.Clip.Split( '|' )[0] ) is not { } clip ) return null;
		System.Numerics.Vector3 pos = System.Numerics.Vector3.Zero; System.Numerics.Quaternion rot = System.Numerics.Quaternion.Identity;
		int f0 = Math.Clamp( (int)MathF.Floor( frame ), 0, clip.Frames - 1 ), f1 = Math.Min( f0 + 1, clip.Frames - 1 ); float u = Math.Clamp( frame - f0, 0, 1 );
		if ( clip.Translations.TryGetValue( "AITrajectory", out var ts ) ) pos = ts.Length == 1 ? ts[0] : System.Numerics.Vector3.Lerp( ts[Math.Min( f0, ts.Length - 1 )], ts[Math.Min( f1, ts.Length - 1 )], u );
		// a clip without a turn of its own for it has the rig's (a quarter turn right, as the others hold it): 11 of the 254 pairs and the monkey
		// bars' clips (2026-12-24: taken as none, those faced a quarter turn off)
		if ( clip.Defaults.Turns.TryGetValue( "AITrajectory", out var rest ) ) rot = rest;
		var first = rot;
		if ( clip.Rotations.TryGetValue( "AITrajectory", out var rs ) ) { rot = rs.Length == 1 ? rs[0] : System.Numerics.Quaternion.Slerp( rs[Math.Min( f0, rs.Length - 1 )], rs[Math.Min( f1, rs.Length - 1 )], u ); first = rs[0]; }
		// the clip's Z ahead, X to the left, Y up are s&box's x, y, z; a turn about the clip's Y is one about s&box's z, the same way round.
		// A mirrored piece plays the clip mirrored (left to right): the trajectory's left and its turns change sign (as the mount's mirrored ways do)
		float yaw = 2 * MathF.Atan2( rot.Y, rot.W ) * 180 / MathF.PI, baseYaw = 2 * MathF.Atan2( first.Y, first.W ) * 180 / MathF.PI;
		if ( cut.Mirror ) return (new System.Numerics.Vector3( pos.Z, -pos.X, pos.Y ), -yaw - 180, -baseYaw - 180);
		return (new System.Numerics.Vector3( pos.Z, pos.X, pos.Y ), yaw, baseYaw);
	}

	/// <summary>The pieces of clips one of those in a sequence plays. A clip whose name another one has as well is named exactly (AntPackage.Exact).</summary>
	static IEnumerable<ClipCut> Cuts( AntPackage p, AntPackage.Item actor, string sequence )
	{
		if ( !actor.Valid || actor.TypeName != "ActorControllerAsset" ) yield break;
		foreach ( var track in actor.Inside( "Tracks" ).Where( t => t.TypeName == "SequenceAnimTrack" ) )
			foreach ( var piece in track.Inside( "Anims" ) )
			{
				if ( p.Find( piece.Guid( "Asset" ) ) is not { Valid: true, TypeName: "ClipControllerAsset" } clip ) continue;
				float perTick = clip.Float( "TimeScale" ) is > 0 and var s ? s : 0.5f;
				string named = clip.String( "__name" ); if ( p.Twice( "ClipControllerAsset", named ) ) named = AntPackage.Exact( named, clip.Guid( "__guid" ) );
				// a piece spans [StartTime + StartInTime, StartTime + EndInTime] ticks of its sequence and plays clip frame (tick - StartTime) x
				// TimeScale x Scale (read 2026-12-21, evprobe antspans: all 936 actors' Length is where their pieces end so; the old reading -
				// frames In x TimeScale played at Scale - fit 818: the fast inside corner ran its clip out at tick 18.7 of 28 and started it again,
				// JumpFastSeq's second piece asked for frames 34..53 of a 22-frame clip). Kept in the cut's terms: From / To in clip frames, Scale =
				// clip frames per 30 fps frame of the sequence (2 x TimeScale x Scale), so a cut's length in ticks is EndInTime - StartInTime.
				float pieceScale = piece.Float( "Scale" ) is > 0 and var k ? k : 1;
				var cut = new ClipCut { Mirror = (piece.Int( "Flags" ) & 1) != 0, Sequence = sequence, Clip = named, At = (piece.Int( "StartTime" ) + piece.Int( "StartInTime" )) * 0.5f, From = piece.Int( "StartInTime" ) * perTick * pieceScale, To = piece.Int( "EndInTime" ) * perTick * pieceScale, Scale = 2 * perTick * pieceScale };
				for ( var bl = p.Find( piece.Guid( "BlendAsset" ) ); bl.Valid && cut.Blend <= 0; bl = bl.Base ) cut.Blend = bl.Float( "BlendTime" );
				if ( cut.To > cut.From ) yield return cut;
			}
	}

	/// <summary>
	/// What two play together, each their own part, made to fit one another: the master, who began it, and the slave it happens to. Their
	/// clips have them where they stand to each other. Master and slave are the game's words for them.
	/// </summary>
	public static IEnumerable<(string Name, List<ClipCut> Cuts, List<ClipMoment> Moments)> Pairs( AntPackage p, Func<string, bool> wanted )
	{
		foreach ( var n in p.Names( "CharacterInteractionControllerAsset" ).Where( wanted ).OrderBy( n => n ) )
		{
			var pair = p.Find( "CharacterInteractionControllerAsset", n ); var slaves = pair.Guids( "SlaveControllerAsset" ); if ( slaves.Length != 1 ) continue;
			foreach ( var (side, id) in new[] { ("_Master", pair.Guid( "MasterControllerAsset" )), ("_Slave", slaves[0]) } )
			{
				var actor = p.Find( id ); string name = n.Replace( '.', '_' ) + side; var cuts = Cuts( p, actor, name ).ToList(); if ( cuts.Count > 0 ) yield return (name, cuts, Marked( p, actor ).ToList());
			}
		}
	}

	/// <summary>What happens during a sequence, as the game has it marked: sounds, the stretch in which a blow counts. Seconds from its beginning.</summary>
	public static List<ClipMoment> Moments( AntPackage p, string sequence )
	{
		var all = new List<ClipMoment>(); var s = p.Find( "SequenceContainerAsset", sequence ); if ( !s.Valid ) return all;
		foreach ( var actor in Actors( p, s ) )
		{
			if ( !actor.Valid || actor.TypeName != "ActorControllerAsset" ) continue; all.AddRange( Marked( p, actor ) );
			// when it may still turn towards whom it is meant for
			foreach ( var track in actor.Inside( "Tracks" ).Where( t => t.TypeName == "SequenceAnimTrack" ) ) foreach ( var w in track.Inside( "WarpersParam" ) ) all.Add( new() { Name = "Warp", At = w.Int( "StartTime" ) / 60f, For = w.Int( "Duration" ) / 60f } );
		}
		return all;
	}

	/// <summary>The tags of a controller. Their times lie in what they are derived from, in ticks.</summary>
	public static IEnumerable<ClipMoment> Marked( AntPackage p, AntPackage.Item controller )
	{
		if ( !controller.Valid || controller.Base is not { Valid: true } common || p.Find( common.Guid( "TagCollectionSet" ) ) is not { Valid: true } set ) yield break; var known = new HashSet<(string, float)>();
		foreach ( var tag in set.Guids( "TagCollectionKeys" ).Select( p.Find ).Where( c => c.Valid ).SelectMany( c => c.Guids( "TagKeys" ) ).Select( p.Find ) )
		{
			if ( !tag.Valid ) continue; float at = 0, lasts = 0; var up = tag; string name = tag.String( "__name" ); int id = 0; Guid switched = default, only = default, branch = default;
			for ( int i = 0; i < 6 && up.Valid; i++, up = up.Base ) { at += up.Float( "StartLinkOffset" ); lasts += up.Float( "EndLinkOffset" ); if ( id == 0 ) id = up.Int( "FbTagId" ); if ( id == 0 ) id = up.Int( "ImpactId" ); if ( switched == default ) switched = up.Guid( "ValueAsset" ); if ( branch == default ) branch = up.Guid( "BranchTypeAsset" ); if ( only == default ) only = up.Guid( "TagEnable" ); }
			string Called( Guid what ) => p.Find( what ) is { Valid: true } o ? o.String( "__name" ) : "";
			// a few states by their own names: one of them, that a fall will be its end (AI.StumbleFalling.WillDie)
			if ( tag.TypeName is "BoolGameStateTag" && Called( switched ) is "AI.Melee.AttackSoundTrigger" or "AI.Attack.Swinging" or "Character.Collision.Hard" or "AI.StumbleFalling.WillDie" or "AI.StumbleLanding.WillDie" ) name = Called( switched );
			// when its body is let go of, as a ragdoll
			else if ( tag.TypeName is "FloatGameStateTag" && Called( switched ) == "Ragdoll.ScriptedFullRagdollWeight" ) name = "Ragdoll";
			// blows it takes or deals by running into something, the weapon it drops, and a fall it dies of
			else if ( tag.TypeName is "QueryTaskTag" && name != "Query.MeleeHit" && Called( tag.Guid( "QueryTaskAsset" ) ) is var task && (task.StartsWith( "AI.Query." ) || task is "Query.DropCurrentWeapon" or "Query.Damage.DeathFall") ) name = task;
			// from where on it can be knocked out of it by a wall or by somebody; and where one comes into it that has been struck
			else if ( tag.TypeName is "BranchOutPointTag" && Called( tag.Guid( "BranchTypeAsset" ) ) is "Collision" or "CollisionWorld" ) name = Called( tag.Guid( "BranchTypeAsset" ) );
			// from when on the game goes over into whatever is next, long before the clip is at its end
			else if ( tag.TypeName.EndsWith( "BranchOutPointTag" ) && Called( branch ) is "Ai_EndBranch" or "EndBranch" or "CL_LocoEnd" or "CL_LocoBranchToTurn" or "CL_LocoStop" ) { name = "Leave"; id = 0; }
			else if ( tag.TypeName.EndsWith( "BranchOutPointTag" ) && Called( branch ) == "ExitToBeatdownBranch" ) { name = "FollowUp"; id = 0; }
			// nothing knocks it out of this, and here its head goes its own way
			else if ( tag.TypeName is "BoolGameStateTag" && Called( switched ) == "Ai.InvulnerableToAttacks" ) { name = "Unmoved"; id = 0; }
			else if ( tag.TypeName is "BoolGameStateTag" && Called( switched ) == "AI.DisablePA" ) { name = "OwnHead"; id = 0; }
			// a turn is done, and the gun may be pointed again
			else if ( tag.TypeName is "BoolGameStateTag" && Called( switched ) == "AI.EndTurning" ) { name = "AimsAgain"; id = 0; }
			// in a row of light blows: where one comes into the next, and where it is broken off if none follows
			else if ( tag.TypeName is "BranchInWindowTag" && Called( tag.Guid( "BranchType" ) ) == "ComboIn" ) { name = "ComboIn"; id = 0; }
			else if ( tag.TypeName.EndsWith( "BranchOutPointTag" ) && Called( branch ) == "ComboFail" ) { name = "ComboFail"; id = 0; }
			// where Faith's kick lands; its sound is hers
			else if ( tag.TypeName is "FbImpactTagAsset" ) { name = "Impact"; id = 0; }
			else if ( tag.TypeName is "BranchInWindowTag" && Called( tag.Guid( "BranchType" ) ) == "StumbleIn" ) name = "StumbleIn";
			// a paired attack (COMBAT_MAP 2b): where the struck one takes the blow (Future.SavedDamageToApply), and the approach window
			else if ( tag.TypeName is "DamageTag" ) { name = "Damage"; id = 0; }
			else if ( tag.TypeName is "BranchInWindowTag" && Called( tag.Guid( "BranchType" ) ) == "TicksToTargetIn" ) { name = "TicksToTargetIn"; id = 0; }
			else if ( tag.TypeName is not ("FbTagAsset" or "MovementImpactTagAsset") && name != "Query.MeleeHit" ) continue;
			if ( known.Add( (name, at) ) ) yield return new() { Name = name, Id = id, At = at / 60, For = lasts / 60, OnlyDead = Called( only ) == "Character.IsDead" };
		}
	}
}

/// <summary>Something that happens while a clip plays.</summary>
public sealed class ClipMoment
{
	/// <summary>The game's name for it: BatonAttack, AICollisionWall, Query.MeleeHit.</summary>
	public string Name; public int Id; public float At, For;
	/// <summary>It only counts for somebody who has died by then.</summary>
	public bool OnlyDead;
	public ClipMoment Later( float seconds ) => new() { Name = Name, Id = Id, At = At + seconds, For = For, OnlyDead = OnlyDead };
}
