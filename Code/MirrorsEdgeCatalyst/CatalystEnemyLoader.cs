using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;
using Sandbox.Npcs;
using Sandbox.Npcs.Layers;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The animations of Catalyst's enemies, read once per kind from the city's ANT package (295 MB, only held while it is gone
/// through): the poses for the model, and what each clip travels and turns for the body to move by.
/// Nothing in here may wait for a thread: s&amp;box loads a prefab while its main thread stands still, and if that happens inside
/// something asynchronous, nothing asynchronous in the loader ever goes on (found 2026-12-17 by freezing the editor).
/// </summary>
static class EnemyClips
{
	static readonly Dictionary<string, Dictionary<string, MotionClip>> sets = new();
	internal static void Clear() { lock ( sets ) { sets.Clear(); muscles.Clear(); grips.Clear(); spaces.Clear(); } lock ( falls ) falls.Clear(); }

	static readonly Dictionary<string, RagdollMuscles> muscles = new();
	/// <summary>How strong the dead of a family still are; read with its animations.</summary>
	public static RagdollMuscles Muscles( string family ) { lock ( sets ) return muscles.GetValueOrDefault( family ); }

	static readonly Dictionary<string, AimSpace> spaces = new();
	/// <summary>How those with guns point them; read with their animations.</summary>
	public static AimSpace Aims( string family ) { lock ( sets ) return spaces.GetValueOrDefault( family ); }
	static readonly Dictionary<string, Transform> grips = new();
	/// <summary>
	/// How something lies in the right hand, for a family whose animations leave the weapon's bone where it was: a Sentinel has no weapon,
	/// but the Omnistat Agent, who is one, has a knife. It lies as the Protector's baton does (ours: the game only shows him in a cutscene).
	/// </summary>
	public static Transform? Grip( string family ) { lock ( sets ) return grips.TryGetValue( family, out var g ) ? g : null; }

	/// <summary>What the animations' states are called that settings give values to: AI.Setting.StumblWallDamage.</summary>
	public static readonly Dictionary<Guid, string> States = new();

	/// <summary>
	/// The tables of the animation package by which they fall (2026-12-18): of their own accord the loop and the landing, by how far down the floor was
	/// (Falling Node, Land Node); struck over an edge the step over it, the loop and the landing, each also in a version for those it is the end of
	/// (Offbalance, Melee Falling and Melee Landing Node).
	/// </summary>
	public const string Drops = "Ai.FallingMovement_LoopContextDatabase", Lands = "Ai.LocoLandDatabase", Tips = "Ai.OffBalanceDatabase", Plunges = "Ai.FallingMelee_LoopContextDatabase", Hits = "Ai.LandingContextDatabase";
	static readonly Dictionary<string, AntChoices> falls = new();

	/// <summary>The clip a table has for the states as they are, by its name; null if the table has none.</summary>
	public static string Falls( string table, Func<string, float> state ) { lock ( falls ) return falls.GetValueOrDefault( table )?.Pick( state ) is { } sequence ? Named( sequence ) : null; }

	/// <summary>
	/// The tables the game picks the rest by (AI_MAP section 10): blows from a run (CL_LocoMelee) and from the spot (CL_LocoIdleAttack), drawing the
	/// weapon (the deploy table), the Enforcer's blows up close (AI.ReactiveAttackContextDatabase), and the way over a path link and down from one.
	/// </summary>
	public const string RunBlows = "CL_LocoMelee", StandBlows = "CL_LocoIdleAttack", Deploys = "CL_LocolDeployStartContextDatabase", Reactive = "AI.ReactiveAttackContextDatabase", Links = "CL_LocoPathlinkContextDatabase", LinkLandings = "CL_PathLink_JumpDownLanding_Database";
	static readonly string[] Picked = { RunBlows, StandBlows, Deploys, Reactive, Links, LinkLandings };
	static readonly Dictionary<string, AntChoices> picks = new();

	/// <summary>The clip one of those tables has for the states as they are, the row that fits best (<see cref="AntChoices.PickBest"/>); null if none fits.</summary>
	public static string Pick( string table, Func<string, float> state ) { lock ( falls ) return picks.GetValueOrDefault( table )?.PickBest( state ) is { } sequence ? Named( sequence ) : null; }
	/// <summary>Whether a table has rows for a kind at all: if it has, and none fits, there is nothing to play (the Shock Protector's blows need his glove charged).</summary>
	public static bool Covers( string table, int archetype ) { lock ( falls ) return picks.GetValueOrDefault( table )?.For( "Ai.Archetype", 1 << archetype ).Any() == true; }

	/// <summary>The kinds of a family, as bits of Ai.ArchetypeEnum: Sentinel, Enforcer, Protector, ShockProtector, SubProtector.</summary>
	static int Archetypes( string family ) => family switch { "Sentinel" => 1, "Enforcer" => 2, _ => 4 | 8 | 16 };

	/// <summary>What a clip made of a sequence is called: the sequence's name without Seq.</summary>
	static string Named( string sequence ) => sequence.EndsWith( "_Seq" ) ? sequence[..^4] : sequence.EndsWith( "Seq" ) ? sequence[..^3] : null;

	/// <summary>What AI.Face does in the game: idle on patrol, ready in a fight, and the faces of striking and being struck.</summary>
	static (string First, string Then) FaceOf( string clip ) => clip.EndsWith( "_Death" ) || clip.Contains( "_DeathToMaster_" ) && clip.EndsWith( "_Master" ) || clip.Contains( "_Takedown_" ) || Shot.Contains( clip ) ? ("Face_Hitreaction_Body", "Face_Hitreaction_Body") : clip.Contains( "_Stumble" ) || clip.Contains( "_FromBehind_" ) || clip.Contains( "_Collision_" ) || clip.StartsWith( "EnemyCollision_" ) || clip.Contains( "_Falling_" ) ? ("Face_Hitreaction_Body", "Face_Ready")
		: clip.Contains( "_Attack_" ) ? ("Face_Attack", "Face_Ready") : clip.Contains( "_Patrol_" ) && !clip.Contains( "_To_Combat" ) ? ("Face_Idle", null) : ("Face_Ready", null);

	/// <summary>Whose animations a type plays, and which of them: Catalyst names them so. That names decide it, and not the game's own state machines, is ours for now.</summary>
	public static string Family( string type ) => type.Contains( "Sentinel" ) ? "Sentinel" : type.StartsWith( "AIRanged" ) || type == "RangedDummy" ? "Enforcer" : "Protector";

	/// <summary>Those who are in the mount so far.</summary>
	static readonly string[] Families = { "Protector", "Sentinel", "Enforcer" };

	/// <summary>Whose blows it has, if not its family's: the Shock Protector moves like a Protector, but strikes with his glove.</summary>
	public static string Arms( string type ) => type.Contains( "ShockProtector" ) ? "ShockProtector" : null;

	static readonly string[] Steady = { "_Combat_Run_Fwd", "_Combat_Jog_Fwd", "_Patrol_Walk_Fwd" };

	/// <summary>What Faith's blows do to them: they stumble away from her. These takes are for the sequences only.</summary>
	static bool Struck( string clip, string family ) => clip.StartsWith( "Melee_Move_Attack_" ) && !clip.Contains( "Shock" ) && (clip.StartsWith( "Melee_Move_Attack_Stumble_" ) && clip.EndsWith( "_" + family )
		|| clip.EndsWith( $"_{family}_Enemy" ) && !clip.Contains( "_FromBehind_" ) && !clip.Contains( "Takedown" ) && !clip.Contains( "Slide" ) && !clip.Contains( "Jump" ) && !clip.Contains( "Bwd" ));

	/// <summary>Being shot, which nobody is in Catalyst: they are left in its data.</summary>
	static readonly string[] Shot = { "DeathStandChest", "Death_Stand_Front_Body_Shotgun", "Death_Stand_Back_Body_Shotgun" };

	/// <summary>What a Sentinel's quick answer is put together from; he has borrowed it from those who fight with bare hands.</summary>
	static readonly string[] Bare = { "Unarmed_Combo_Stand_Up_03", "Melee_Unarmed_Right_01A" };

	static bool Wanted( string clip, string family )
	{
		// the Protectors are all one family; the one with the glove has blows of his own in it
		if ( family == "Protector" && (clip.StartsWith( "ShockProtector_Attack_" ) || clip.StartsWith( "ShockProtector_RunFwd_Attack_" ) || clip.StartsWith( "ShockProtector_NOLOWER_" )) ) return true;
		if ( family == "Sentinel" && (Bare.Contains( clip ) || clip is "Fighter_DeployA" or "Fighter_DeployB") ) return true;
		if ( Struck( clip, family ) ) return true;
		if ( Shot.Contains( clip ) ) return true;
		if ( family == "Enforcer" && (clip.StartsWith( "Enforcer_Combat_Walk_" ) && !clip.Contains( "_Aim_" ) || clip.StartsWith( "Enforcer_Combat_Idle_Attack_" ) || clip.StartsWith( "Enforcer_Patrol_Idle_" ) || clip is "Enforcer_Reload_Stand" or "Enforcer_Combat_Aim_IdleAdd") ) return true;
		if ( !clip.StartsWith( family + "_" ) && !clip.StartsWith( "T_" + family + "_" ) ) return false;
		string what = clip[(clip.IndexOf( family ) + family.Length + 1)..];
		return what is "Patrol_Idle" or "Patrol_Walk_Fwd" or "Combat_To_Patrol" or "Combat_Run_Hit_Fwd" || what.StartsWith( "Patrol_To_Combat" ) && !what.Contains( "Warning" ) || what.StartsWith( "Combat_Idle" ) || what is "Combat_Jog_Fwd" or "Combat_Run_Fwd" or "Combat_Run_Bwd" or "Combat_Run_Bwd_Start" or "Combat_Run_Bwd_Stop"
			|| what.StartsWith( "Combat_Aim_Turn" ) || what.StartsWith( "Combat_Run_Fwd_St" ) || what.StartsWith( "Combat_Jog_Fwd_St" ) || what.StartsWith( "Patrol_Walk_Fwd_St" ) || what.StartsWith( "Fine_Movement" ) && !what.Contains( "Patrol" )
			|| what.StartsWith( "Combat_Run_Fwd_Turn_" ) || what.StartsWith( "Combat_Jog_Fwd_Turn_" ) || what.StartsWith( "Attack_" ) || what.StartsWith( "Wall_Collision" ) || what.StartsWith( "Falling_Off_Ledge" );
	}

	public static Dictionary<string, MotionClip> Of( CatalystMount host, string family )
	{
		// a code reload keeps this table: what was read by older code is read again (2026-12-20: the melee pairs were added)
		lock ( sets ) { if ( setsRead != SetsVersion ) { sets.Clear(); setsRead = SetsVersion; } return sets.TryGetValue( family, out var known ) ? known : sets[family] = Read( host, family ); }
	}
	const int SetsVersion = 2; static int setsRead;

	/// <summary>
	/// Every pair Faith's attacks can come to with one of these kinds (the three melee tables, their rows for the kinds' Ai.Archetype bits and
	/// every row below those). The pair names as the game has them.
	/// </summary>
	public static HashSet<string> MeleePairs( AntPackage package, int archetypes )
	{
		var all = new HashSet<string>();
		foreach ( var root in AntPick.ReadRoots( package ).Where( r => r?.Table is not null ) )
		{
			int field = root.Table.Fields.FindIndex( f => f.State == "Ai.Archetype" );
			for ( int r = 0; r < root.Rows.Count; r++ ) if ( root.Rows[r] is { } row && (field < 0 || (root.Table.Rows[r].Bits[field] & archetypes) != 0) ) all.UnionWith( row.AllPairs() );
		}
		return all;
	}

	/// <summary>The same for a model, with the faces of the one who wears it: each kind of head has a library of its own.</summary>
	public static List<MotionClip> With( CatalystMount host, string family, string library )
	{
		var skeleton = SkeletonOf( host ); var faces = host.Faces; var head = (faces.Named( library ?? family ) ?? faces.Named( family ))?.On( skeleton ); var set = Of( host, family ); var worn = new List<MotionClip>();
		var calm = faces["Face_Idle"]; var shown = new Dictionary<string, FaceTake>(); FaceTake Shown( string name ) { if ( name is null ) return null; if ( !shown.TryGetValue( name, out var t ) ) shown[name] = t = faces[name]?.Eyes( calm ); return t; }
		foreach ( var clip in set.Values ) { var (first, then) = FaceOf( clip.Name ); worn.Add( head is null ? clip : clip.Wearing( head, Shown( first ), Shown( then ) ) ); }
		if ( head is not null && faces["Face_Dead"] is { } dead && set.GetValueOrDefault( family + "_Combat_Idle" ) is { } stands ) worn.Add( new MotionClip { Name = "Face_Dead", FrameRate = 30, Frames = [stands.Frames[0], stands.Frames[0]], Way = new System.Numerics.Vector3[2], Turn = new float[2] }.Wearing( head, dead ) );
		return worn.OrderBy( c => c.Name ).ToList();
	}

	public static Skeleton SkeletonOf( CatalystMount host ) => host.Skeletons.All.First( s => s.Name.EndsWith( "/skeleton_enemy", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>Having had enough of one kind of blow, it stumbles only a step and strikes back out of it (StumbleBatonDatabase).</summary>
	public static string Counter( string family, string arms = null ) => $"Melee_Move_Attack_Stand_Bwd_Step_{(arms is null ? family : "Shock_Protector")}_Enemy_Stumble_Counter";

	/// <summary>The step back to where it stands ready again, when a row of light blows has been broken off (AI.OutOfMeleeDatabase: with a baton, with bare hands, with a gun).</summary>
	public static string BreaksOff( string family ) => family switch { "Protector" => "Baton_OutOfMelee", "Sentinel" => "Unarmed_OutOfMelee", "Enforcer" => "Rifle_OutOfMelee", _ => null };

	/// <summary>What it answers with out of a stumble, at once (AI.ImmediateCounter). Null for the first Protectors: they have none.</summary>
	public static string Answer( string type ) => type.Contains( "ShockProtector" ) ? "ShockProtector_Attack_Stand_Low_Fwd" : type.Contains( "Sentinel" ) ? "Unarmed_Attack_Stand_Low_Fwd" : type == "AIMelee_Protector" ? "Protector_Attack_Idle_Fwd_2m" : null;

	static Dictionary<string, MotionClip> Read( CatalystMount host, string family )
	{
		var fs = host.Frostbite; var skeleton = SkeletonOf( host );
		var package = new AntPackage( fs.Read( fs.Res["animations/antanimations/levels/sp/sp_maincity/sp_maincity_win32_antstate"] ) );
		var set = new Dictionary<string, MotionClip>(); muscles[family] = RagdollMuscles.Read( package, family == "Enforcer" ? "Enforcer" : "Sentinel" );
		lock ( States ) if ( States.Count == 0 ) foreach ( var (asset, name) in package.Exported( "FloatAsset", "AI.Setting." ) ) States[asset] = name;
		// Running into one of their own kind. Of the pairs only those are read that can come about: with their settings (StumblAIVsAI.Victim) a
		// Protector or a Sentinel who is run into never dies of it, but a Sub-Protector and a Shock Protector can, who move as Protectors do.
		// It may be one of another kind as well: then this one's part is read here, and the other's with the other.
		static string Called( string sequence ) => Named( sequence );
		// how it falls: whatever the tables have for its kinds; the loops are not come into from a stumble, but from the step over the edge, and are played from their beginning
		lock ( falls ) if ( falls.Count == 0 ) foreach ( var table in new[] { Drops, Lands, Tips, Plunges, Hits } ) if ( AntChoices.Read( package, table ) is { } read ) falls[table] = read;
		lock ( falls ) if ( picks.Count == 0 ) foreach ( var table in Picked ) if ( AntChoices.Read( package, table ) is { } read ) picks[table] = read;
		HashSet<string> fallen, loops; lock ( falls ) { fallen = falls.Values.Concat( picks.Where( t => t.Key != Reactive || family == "Enforcer" ).Select( t => t.Value ) ).SelectMany( t => t.For( "Ai.Archetype", Archetypes( family ) ) ).Select( Named ).Where( n => n is not null ).ToHashSet(); loops = falls.Where( t => t.Key is Drops or Plunges ).SelectMany( t => t.Value.Rows ).Select( r => Named( r.Sequence ) ).ToHashSet(); }
		// the ways over path links, also those the tables only reach through a blend (jump-ups by height, falls of 1, 2, 4 and 7 m)
		bool Builds( string name ) => fallen.Contains( name ) || name.StartsWith( "Traversal_" + family + "_" ) || name.EndsWith( $"_{family}_Enemy_Stumble" ) || name.StartsWith( family + "_Falling_Off_Ledge" ) || name.StartsWith( family + "_Attack_" ) || family == "Protector" && (name.StartsWith( "ShockProtector_Attack_" ) || name == Counter( family, "ShockProtector" )) || family == "Sentinel" && name == Answer( "Sentinel" ) || family == "Enforcer" && (name == "T_Enforcer_Reload" || name.StartsWith( "Enforcer_Patrol_Idle_Attack_" )) || name == Counter( family ) || name == BreaksOff( family );
		var sequences = AntSequences.Read( package ).Values.SelectMany( c => c ).GroupBy( c => c.Sequence ).ToList(); var needed = sequences.Where( s => Called( s.Key ) is { } n && Builds( n ) ).SelectMany( s => s ).Select( c => c.Clip ).Where( c => !Wanted( c, family ) ).ToHashSet();
		var pairs = Families.SelectMany( other => AntSequences.Pairs( package, n => (n.StartsWith( $"EnemyCollision.{family}.On.{other}." ) || n.StartsWith( $"EnemyCollision.{other}.On.{family}." )) && !n.Contains( ".Low." ) && (n.Contains( ".Light." ) || n.Contains( ".DeathToMaster" ) || n.Contains( ".On.Protector" )) ) )
			.Where( p => p.Name.EndsWith( "_Master" ) ? p.Name.StartsWith( $"EnemyCollision_{family}_" ) : p.Name.Contains( $"_On_{family}_" ) ).DistinctBy( p => p.Name ).ToList();
		// How Faith's last kick sends them down, from in front and from behind, upwards or to a side. Both have their part in it: here the one
		// who is kicked is the master, and her part only says when it lands.
		var kicks = AntSequences.Pairs( package, n => n.StartsWith( family + ".Stand.MoveAttack." ) && n.EndsWith( ".Takedown" ) && !n.Contains( ".Back." ) ).ToList(); pairs.AddRange( kicks.Where( k => k.Name.EndsWith( "_Master" ) ) );
		// Faith's light blows, one after the other: what each does to them, up to the one that is blocked and answered with a shove
		// Faith's paired attacks (COMBAT_MAP 2b/2c): this one's half (the master's) of every pair the three melee tables come to for its kinds,
		// joined as its own clip under "Pair_" + the half's name (apart from the light rows and kicks above, which are cut for other uses)
		var archetypes = Archetypes( family ); var melee = AntSequences.Pairs( package, MeleePairs( package, archetypes ).Contains ).Where( k => k.Name.EndsWith( "_Master" ) ).ToList();
		var lights = AntSequences.Pairs( package, n => Combos( family ).Any( n.StartsWith ) ).ToList(); pairs.AddRange( lights.Where( k => k.Name.EndsWith( "_Master" ) ) ); var paired = pairs.SelectMany( p => p.Cuts ).Concat( melee.SelectMany( p => p.Cuts ) ).Select( c => c.Clip ).ToHashSet();
		// a take whose name another has as well is read by its id (Loco_Land@1c530800)
		foreach ( var name in package.Names( "ClipControllerAsset" ).Concat( needed.Concat( paired ).Where( n => n.Contains( '@' ) ).Distinct() ).Where( n => Wanted( n, family ) || paired.Contains( n ) || needed.Contains( n ) ).OrderBy( n => n ) )
			try
			{
				// the ways over path links keep where their Connect bone is: the edge they are made for (CatalystEnemy.Links)
				if ( MotionClip.Read( package, name, "Enemy", skeleton, name.StartsWith( "Traversal_", StringComparison.Ordinal ) ) is not { } clip ) continue;
				if ( name.Contains( "_Collision_" ) || paired.Contains( name ) ) clip.Align( skeleton ); else clip.FaceAhead( skeleton ); set[name] = clip;
			}
			catch ( Exception ex ) { Log.Trace( $"Catalyst: animation {name}: {ex.Message}" ); }
		if ( family == "Sentinel" && Array.IndexOf( skeleton.Bones, "Wep_Root" ) is >= 0 and var held && Array.IndexOf( skeleton.Bones, "RightHand" ) is >= 0 and var hand && MotionClip.Read( package, "Protector_Combat_Idle", "Enemy", skeleton ) is { } armed )
		{ var pose = skeleton.ToModel( armed.Frames[0] ); grips[family] = CatalystLevel.ToTransform( pose[hand] ).ToLocal( CatalystLevel.ToTransform( pose[held] ) ).ToWorld( new Transform( Vector3.Zero, Rotation.FromPitch( 90 ) ) ); }     // a blade points up from its grip where a baton points ahead
		// The game does not play them whole: its sequences cut off the run-up and the end, and go a little faster or slower. Two attacks
		// also have each other's names, and only the sequences have them right.
		var takes = new Dictionary<string, MotionClip>( set );
		foreach ( var sequence in sequences )
		{
			string name = Called( sequence.Key ); if ( name is null || !(takes.ContainsKey( name ) && !needed.Contains( name )) && !Builds( name ) ) continue;
			// the steady run or walk before and after is in there for fading; that one is played by itself here
			var own = sequence.Where( c => !Steady.Any( c.Clip.EndsWith ) ).ToList();
			if ( MotionClip.Join( name, own.Count > 0 ? own : sequence.ToList(), takes.GetValueOrDefault ) is not { } cut ) continue;
			float begins = (own.Count > 0 ? own : sequence.ToList()).Min( c => c.At ) / 30; cut.Moments = AntSequences.Moments( package, sequence.Key ).Select( m => m.Later( -begins ) ).Where( m => m.At > -0.02f ).ToList();
			// It begins with waiting for Faith's kick to arrive. Whoever is struck comes into it where the game has it marked.
			set[name] = !loops.Contains( name ) && cut.Moments.FirstOrDefault( m => m.Name == "StumbleIn" ) is { At: > 0 } struck ? cut.From( struck.At ) : cut;
		}
		// what a gunman stands in with his gun up is breathing on top of the pose for straight ahead; it has no name of its own
		if ( family == "Enforcer" && set.GetValueOrDefault( "Enforcer_Combat_Aim_IdleAdd" ) is { } up ) { set["Enforcer_Combat_Idle"] = new() { Name = "Enforcer_Combat_Idle", FrameRate = up.FrameRate, Frames = up.Frames, Way = up.Way, Turn = up.Turn }; spaces[family] = AimSpace.Read( package, skeleton, family ); }
		foreach ( var (name, cuts, moments) in pairs ) if ( MotionClip.Join( name, cuts, takes.GetValueOrDefault ) is { } part )
			{
				part.Moments = moments; set[name] = part;
				if ( Combos( family ).Any( c => name.StartsWith( c.Replace( '.', '_' ) ) ) )
				{
					// from the moment her blow lands; which one it is in the row is its letter. All of a row are cut from one take, and each has the blows before its own in it as well
					set.Remove( name ); int nth = name[^8] - 'A'; float comes = moments.FirstOrDefault( m => m.Name == "ComboIn" )?.At ?? 0; if ( lights.FirstOrDefault( l => l.Name == name.Replace( "_Master", "_Slave" ) ).Moments?.Where( m => m.Name == "Impact" && m.At >= comes - 0.02f ).Select( m => m.At ).DefaultIfEmpty( -1 ).Min() is not (> 0 and var hits) || nth is < 0 or > 5 ) continue;
					string light = (name.StartsWith( "ShockProtector" ) ? "ShockProtector" : family) + (name.StartsWith( "Rifle_" ) ? "_Light2_" : "_Light_") + nth; var after = part.From( hits ); set[light] = new() { Name = light, FrameRate = after.FrameRate, Frames = after.Frames, Way = after.Way, Turn = after.Turn, Moments = after.Moments, Faces = after.Faces };
					// the row is broken off here if no other blow follows; a Protector's last one goes on into the shove
					if ( !(family == "Protector" && nth == 3) && after.Moments.FirstOrDefault( m => m.Name == "ComboFail" ) is { } fails ) set[light].Moments = [.. after.Moments, new() { Name = "Leave", At = fails.At }]; continue;
				}
				if ( !name.Contains( "_Takedown_" ) ) continue;
				// it begins with the kick's landing, and they have turned by then
				part.Faces = 0; if ( kicks.FirstOrDefault( k => k.Name == name.Replace( "_Master", "_Slave" ) ).Moments?.FirstOrDefault( m => m.Name == "Impact" ) is { } lands ) set[name] = part.From( lands.At );
			}
		// there is no mark in those: they are played to their end
		foreach ( var (name, cuts, moments) in melee ) if ( MotionClip.Join( "Pair_" + name, cuts, takes.GetValueOrDefault ) is { } half ) { half.Moments = moments; set[half.Name] = half; }
		foreach ( var name in Shot ) if ( set.GetValueOrDefault( name ) is { } shot ) shot.Moments = [new() { Name = "Ragdoll", At = shot.Duration - 0.3f, For = 0.3f }];
		foreach ( var take in takes.Keys.Where( k => Struck( k, family ) || paired.Contains( k ) || Bare.Contains( k ) || needed.Contains( k ) ) ) if ( !sequences.Any( s => Called( s.Key ) == take && Builds( take ) ) ) set.Remove( take );
		foreach ( var clip in set.Values )
		{
			if ( clip.Moments.Count == 0 && takes.ContainsKey( clip.Name ) ) clip.Moments = AntSequences.Marked( package, package.Find( "ClipControllerAsset", clip.Name ) ).ToList();
			clip.FindSteps( skeleton );
		}
		foreach ( var blow in set.Values.Where( c => c.Name.Contains( "_Attack_" ) && (c.Name.StartsWith( family ) || c.Name.StartsWith( "ShockProtector" ) || c.Name.StartsWith( "Unarmed" )) || c.Name.EndsWith( "_Stumble_Counter" ) ) ) blow.FindStrike( skeleton, family == "Protector" && !Gloved( blow.Name ) ? Baton : 0 );
		static bool Gloved( string name ) => name.StartsWith( "ShockProtector" ) || name.Contains( "_Shock_Protector_" );
		return set;
	}

	/// <summary>The rows of light blows that end in a block, by kind (the last of an Enforcer's would be his end).</summary>
	static string[] Combos( string family ) => family switch { "Protector" => ["Protector.ComboBlock.3Hit.", "ShockProtector.ComboBlock.3Hit."], "Sentinel" => ["Sentinel.ComboBlock.2Hit."], "Enforcer" => ["Enforcer.Combo.2A", "Enforcer.Combo.2B", "Enforcer.Combo.2C", "Enforcer.Combo.2D", "Rifle.Combo.Stand.Up.1A", "Rifle.Combo.Stand.Up.1B", "Rifle.Combo.Stand.Up.1C", "Rifle.Combo.Stand.Up.1D"], _ => [] };

	/// <summary>Metres from the hand to the end of the drawn baton.</summary>
	const float Baton = 0.5f;
}

/// <summary>One skinned mesh of an enemy, the first with the animations; the others follow its bones.</summary>
public sealed class EnemyModelLoader( string mesh, string family, bool closed = false, string faces = null ) : ResourceLoader<CatalystMount>
{
	protected override object Load()
	{
		if ( family is null ) return MeshSetModelLoader.Make( Host, mesh, Path, follows: true, stiff: mesh.Contains( "/cpf_baton", StringComparison.OrdinalIgnoreCase ) ? closed ? MotionClip.Closed : MotionClip.Drawn : null );
		var skeleton = EnemyClips.SkeletonOf( Host );
		return MeshSetModelLoader.Make( Host, mesh, Path, EnemyClips.With( Host, family, faces ), Ragdoll.Read( Host.Frostbite, family == "Enforcer" ? "enforcerphysics_win32" : "sentinelphysics_win32", skeleton ), skeleton );
	}
}

/// <summary>
/// How much room somebody takes who stands: nothing to be seen, only a size, by which Sandbox puts them down. The first part of the body was no measure
/// for that: where it is a head, they were put a metre and a half into the floor and fell through the world (user report 2026-12-17), and with the arms
/// stretched out as they are modelled no place was ever wide enough.
/// </summary>
public sealed class EnemySizeLoader : ResourceLoader<CatalystMount>
{
	protected override object Load()
	{
		const float metre = MeshSetModelLoader.MetresToUnits; var mesh = new Mesh( Path, Material.Load( "materials/default/white.vmat" ) );
		var speck = new[] { new Vector3( 0, 0, 0 ), new Vector3( 0.01f, 0, 0 ), new Vector3( 0, 0.01f, 0 ) }.Select( p => new MeshSetModelLoader.Vertex { Position = p, Normal = Vector3.Up, Tangent = new Vector4( 1, 0, 0, 1 ), Color = new Color32( 255, 255, 255, 255 ) } ).ToArray();
		mesh.CreateVertexBuffer( speck.Length, speck.AsSpan() ); mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 }.AsSpan() ); mesh.Bounds = new BBox( new Vector3( -0.35f, -0.35f, 0 ) * metre, new Vector3( 0.35f, 0.35f, 1.92f ) * metre );
		return Model.Builder.WithName( Path ).AddMesh( mesh ).Create();
	}
}

/// <summary>An enemy to spawn, tagged "npc" so that Sandbox lists it with the NPCs.</summary>
public sealed class EnemyLoader : ResourceLoader<CatalystMount>
{
	readonly string template; readonly string title; readonly Func<string, bool, EnemyModelLoader> model;
	/// <summary>The weapon put away, if it comes in two ways.</summary>
	public EnemyModelLoader Closed;
	/// <summary>How much room they take.</summary>
	public EnemySizeLoader Size;

	public EnemyLoader( string template, string title, Func<string, bool, EnemyModelLoader> model ) { this.template = template; this.title = title; this.model = model; Tags.Add( "npc" ); }

	/// <summary>Faith's blows are Catalyst's measure of what an enemy takes; so much of s&amp;box's damage is one of them (ours).</summary>
	internal const float Blow = 20;

	protected override async Task<object> LoadAsync()
	{
		var kind = EnemyKind.Read( Host.Frostbite, template ) ?? throw new InvalidDataException( $"{template}: no enemy" ); const float metre = MeshSetModelLoader.MetresToUnits;
		// these are done when they come back, as they load in one go
		var bodies = new List<Model>(); for ( int i = 0; i < kind.Body.Count; i++ ) bodies.Add( await model( kind.Body[i], i == 0 ).GetOrCreate() as Model );
		var weapon = kind.Weapon is null ? null : await model( kind.Weapon, false ).GetOrCreate() as Model;
		var closed = weapon is null || Closed is null ? null : await Closed.GetOrCreate() as Model;
		if ( bodies.FirstOrDefault() is not { IsError: false } ) throw new InvalidDataException( $"{template}: no body" );

		var builder = new PrefabBuilder().WithName( Path ).WithMetadata( "Title", title ).WithMetadata( "Group", Host.Title ).WithMetadata( "PreviewModel", Size.Path );
		using ( builder.Scope() )
		{
			Game.ActiveScene.Enabled = false;
			var go = new GameObject( true, title ) { NetworkMode = NetworkMode.Object }; go.Tags.Add( "npc" );
			SkinnedModelRenderer first = null;
			SkinnedModelRenderer Dress( Model m, string name )
			{
				if ( m is null || m.IsError ) return null;
				var r = new GameObject( go, true, name ).AddComponent<SkinnedModelRenderer>(); r.UseAnimGraph = false; r.Model = m;
				if ( first is null ) first = r; else r.BoneMergeTarget = first;
				return r;
			}
			for ( int i = 0; i < bodies.Count; i++ ) Dress( bodies[i], i == 0 ? "body" : "body" + i );
			// a weapon has joints of its own, which the body knows nothing of: it goes into the hand as a whole
			ModelRenderer held = null; if ( weapon is { IsError: false } ) { held = new GameObject( go, true, "weapon" ).AddComponent<ModelRenderer>(); held.Model = closed ?? weapon; }
			first.Sequence.Name = EnemyClips.Family( kind.Type ) + "_Patrol_Idle"; first.Sequence.Blending = true;

			var capsule = go.AddComponent<CapsuleCollider>(); capsule.Radius = 0.35f * metre; capsule.Start = Vector3.Up * 0.36f * metre; capsule.End = Vector3.Up * 1.5f * metre;
			var body = go.AddComponent<Rigidbody>(); body.MotionEnabled = false; body.MassOverride = 90; body.Locking = new PhysicsLock { Pitch = true, Roll = true };
			var enemy = go.AddComponent<CatalystEnemy>(); enemy.Template = template; enemy.Renderer = first; enemy.Weapon = held; enemy.WeaponDrawn = weapon; enemy.WeaponClosed = closed; enemy.DisplayName = title; enemy.EyeHeight = 1.65f * metre;
			enemy.Health = enemy.MaxHealth = kind.Health * Blow;
			var show = go.GetOrAddComponent<AnimationLayer>(); show.TurnsBody = false; show.EnableFootstepSounds = false;
		}
		return builder.Create();
	}
}
