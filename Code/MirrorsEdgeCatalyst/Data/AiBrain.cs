using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>One node of an enemy's mind: it picks among others, or it is something to do.</summary>
public sealed class AiNode
{
	/// <summary>Catalyst's type without its frills: InOrderSelector, LogicSelector, PreCheck, MeleeAttack, Chase, Idle...</summary>
	public string Kind;
	/// <summary>What its authors called it: "Want to disengage and leave the player alone".</summary>
	public string Name;
	public EbxObject Data;
	/// <summary>The numbers for this kind of enemy, if the node has any.</summary>
	public EbxObject Settings;
	/// <summary>Whether it is something to do, not a choice.</summary>
	public bool IsState;
	public readonly List<AiNode> Children = new();
	/// <summary>What follows when the question it asks is answered; and for a pre-check, the state whose conditions it tries.</summary>
	public AiNode True, False, Checked;

	public float Setting( string name, float otherwise ) => Settings is { } s && s[name] is { } v ? Convert.ToSingle( v ) : otherwise;
	public float Number( string name, float otherwise = 0 ) => Data[name] is { } v ? Convert.ToSingle( v ) : otherwise;
	public string Word( string name ) => Data[name]?.ToString() is { } s ? s[(s.LastIndexOf( '_' ) + 1)..] : null;
	/// <summary>The kind of enemy a question is about.</summary>
	public string Asks;
	/// <summary>
	/// For a BoolSelector that the blueprint's own logic switches: true while whom it fights is farther than this many metres. In aimelee that is
	/// ApproachFromAfar: a Bool set by a CompareFloat of a distance (a Math of two transforms, every 0.3 s) against a Float of 12.
	/// </summary>
	public float? FarThan;
}

/// <summary>
/// The mind of Catalyst's enemies, which is data: a tree of questions and things to do (PamAIBrainComponentData and what it links to).
/// It is gone through from the top, and the first thing to do that can be done now is done. What each of them does is the game's
/// code, so whoever runs this writes that anew.
/// </summary>
public sealed class AiBrain
{
	public AiNode Root;
	/// <summary>AIMelee_Protector and so on.</summary>
	public string Type;
	public IReadOnlyCollection<AiNode> Nodes => nodes.Values;
	readonly Dictionary<int, AiNode> nodes = new();

	static readonly int Children = PrefabWiring.Id( "Children" ), Child = PrefabWiring.Id( "Child" ), True = PrefabWiring.Id( "True" ), False = PrefabWiring.Id( "False" ); const int Checked = -216559390;

	public static AiBrain Read( EbxPartition p, string[] kinds )
	{
		var mind = new AiBrain { Type = kinds[0] }; var links = p.Root.List( "LinkConnections" ).OfType<EbxObject>().Select( l => (From: p.Resolve( l["Source"] ), To: p.Resolve( l["Target"] ), Field: Convert.ToInt32( l["SourceFieldId"] )) ).Where( l => l.From is not null && l.To is not null ).ToList();
		bool Thinks( EbxObject o ) => o.Fields.ContainsKey( "ExtraName" );
		AiNode Make( EbxObject o )
		{
			if ( mind.nodes.TryGetValue( o.Index, out var known ) ) return known;
			string kind = o.Type; foreach ( var frill in new[] { "Data", "Node" } ) if ( kind.EndsWith( frill ) ) kind = kind[..^frill.Length];
			bool state = kind.Contains( "State" ); kind = state ? kind[(kind.IndexOf( "State" ) + 5)..] : kind.StartsWith( "PamAI" ) ? kind[5..] : kind.StartsWith( "AI" ) ? kind[2..] : kind;
			var n = mind.nodes[o.Index] = new AiNode { Kind = kind, Name = o["ExtraName"]?.ToString() ?? "", Data = o, IsState = state, Settings = Pick( p, o.List( "Settings" ), kinds ), Asks = p.Resolve( o["AIType"] )?.Type };
			foreach ( var l in links.Where( l => l.From == o && Thinks( l.To ) ) )
			{
				var to = Make( l.To );
				if ( l.Field == Children || l.Field == Child ) n.Children.Add( to ); else if ( l.Field == True ) n.True = to; else if ( l.Field == False ) n.False = to; else if ( l.Field == Checked ) n.Checked = to;
			}
			return n;
		}
		if ( p.Objects.FirstOrDefault( o => o?.Type == "PamAIBrainComponentData" ) is not { } brain || links.FirstOrDefault( l => l.From == brain && Thinks( l.To ) ).To is not { } root ) return null;
		mind.Root = Make( root );
		// A BoolSelector whose BoolValue is a Bool of the blueprint, set by a CompareFloat whose B is a Float: the distance it is compared with.
		// Which of the compare's two events means "farther" is not known by name; that the selector is true when farther is our reading of ApproachFromAfar.
		var props = p.Root.List( "PropertyConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), To: p.Resolve( c["Target"] ), Field: Convert.ToInt32( c["TargetFieldId"] )) ).Where( c => c.From is not null && c.To is not null ).ToList();
		var events = p.Root.List( "EventConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( (c["Source"] as EbxObject)?["Value"] ?? c["Source"] ), To: p.Resolve( (c["Target"] as EbxObject)?["Value"] ?? c["Target"] )) ).Where( c => c.From is not null && c.To is not null ).ToList();
		foreach ( var n in mind.Nodes.Where( n => n.Kind == "BoolSelector" ) )
			if ( props.FirstOrDefault( c => c.To == n.Data && c.From.Type == "BoolEntityData" ).From is { } flag && events.FirstOrDefault( c => c.To == flag && c.From.Type == "CompareFloatEntityData" ).From is { } compare
				&& props.FirstOrDefault( c => c.To == compare && c.Field == 177639 && c.From.Type == "FloatEntityData" ).From is { } far && props.Any( c => c.To == compare && c.Field == 177636 && c.From.Type == "MathEntityData" ) )
				n.FarThan = Convert.ToSingle( far["DefaultValue"] );
		return mind;
	}

	/// <summary>A type is also all the types it is a kind of: AIMelee_Protector is an AILightMelee, and that an AIMelee.</summary>
	public static bool Is( string[] kinds, string of ) => kinds is not null && of is not null && Array.IndexOf( kinds, of ) >= 0;

	/// <summary>
	/// Of several sets of numbers the one for this kind of enemy, else the one for all; as the game's normal difficulty has it. If there
	/// is neither, the first there is: the Sub-Protectors have the same attacks in their tree as the Protectors, whose numbers are only
	/// down for those, and so has the Echo. That the game takes what is there is our conclusion from that.
	/// </summary>
	public static EbxObject Pick( EbxPartition p, IEnumerable<object> sets, string[] kinds, string difficulty = "Normal" )
	{
		EbxObject best = null; int rank = -1;
		foreach ( var s in sets.Select( s => s as EbxObject ?? p.Resolve( s ) ) )
		{
			if ( s is null ) continue; int near = p.Resolve( s["AISpecialization"] )?.Type is { } whom ? Array.IndexOf( kinds, whom ) is >= 0 and var at ? 100 - at : 0 : 1;
			int r = near * 2 + (s["DifficultySetting"]?.ToString().EndsWith( difficulty ) == true ? 1 : 0); if ( r > rank ) (best, rank) = (s, r);
		}
		return best;
	}
}

/// <summary>An enemy as Catalyst's spawn templates put one together: whose mind, what look, what in its hand.</summary>
public sealed class EnemyKind
{
	public string Template, Type, Title; public AiBrain Brain;
	/// <summary>Its type, and those it is a kind of.</summary>
	public string[] Kinds;
	/// <summary>Skinned meshes of the body, and the weapon's.</summary>
	public readonly List<string> Body = new(); public string Weapon;
	/// <summary>How many of Faith's blows it takes.</summary>
	public float Health = 10;
	/// <summary>
	/// Seconds after its death until the body is frozen (TimeForCorpse: the client AI health copies it and counts it down once dead, 0x14397E870 / 0x143989640;
	/// at nought the client brain switches the animation off, 0x1439336D0 / 0x143981A80), and whether its blueprint then keyframes the physics as well: the
	/// animation manager's event 1579677118 wired to the character physics' SetKeyframed (the gunmen's blueprint only).
	/// </summary>
	public float TimeForCorpse = 10; public bool CorpseKeyframed;
	/// <summary>What it notices, see PamAISensingManagerData.</summary>
	/// <summary>A lamp on the head: which bone, where from it and turned how many degrees; its colour, lumens, metres, and the whole angle.</summary>
	public readonly record struct Lamp( uint Bone, System.Numerics.Vector3 At, System.Numerics.Vector3 Turned, System.Numerics.Vector3 Colour, float Lumens, float Reach, float Angle );
	public Lamp? Headlamp;
	public EbxObject Sensing; public float IdleRange = 1, CombatRange = 1;
	/// <summary>How it fights: how long it keeps at somebody, and how long it then lets them be.</summary>
	public EbxObject Melee;
	/// <summary>What running into things costs it, of its health: values its settings give to states of the animations, by the states' ids.</summary>
	public readonly Dictionary<Guid, float> States = new();

	/// <summary>
	/// What somebody was struck out of, as the game numbers it (Damage.DamageTypeEnum of the animation package): standing, jumping, and so on.
	/// The last three are for what does not come from a player's own body: something thrown, a strong blow, and one that sends them far.
	/// </summary>
	public const int Stand = 2, Jump = 3, SlideKick = 4, Run = 5, RunJump = 6, Crouch = 7, FromAbove = 9, Thrown = 11, Far = 8;
	/// <summary>How far it still goes once it has had enough of a kind of blow (FedUpStumbleType).</summary>
	public int FedUp = 1;
	/// <summary>How far it can strike somebody, in metres, and how far to either side of it, in degrees (its customization says so: CL_Ant.melee.strike.reach, CL_Game.melee.attack.cone.angle).</summary>
	public float Reach = 2.5f, Cone = 45;
	/// <summary>Which of Ai.ArchetypeEnum it is, as its customization writes it (0 Sentinel, 1 Enforcer, 2 Protector, 3 ShockProtector, 4 SubProtector); null without.</summary>
	public int? Archetype;
	/// <summary>
	/// Weapon.Type, as its customization writes it (the other enumeration state they write: Sentinel 0, Enforcer 1, Protector 2, SubProtector 2; the Shock
	/// Protector writes none, so it keeps the default, 0). The deploy table's column of that name is matched with it: Sub-Protectors draw the baton and the
	/// Shock Protector draws nothing, as in the game (the user, 2026-12-19), though the data names Ai.Archetype as that column's driver.
	/// </summary>
	public int WeaponType;
	readonly Dictionary<(int Attack, bool Behind), int> stumbles = new(); readonly Dictionary<int, string> classes = new(); readonly Dictionary<string, int> repeats = new(); int stumblesElse = 1, stumblesElseBehind = 2;
	/// <summary>Seconds after which blows of one class are no longer counted together (RepititionCountResetInterval).</summary>
	public float ForgetsBlows = 5;
	/// <summary>By the game's numbers for parts of a body (ImpactZone: 1 head, 2 chest, 3 belly, 4 legs, 5 arms, 6 neck): which sound, and which material of the grid.</summary>
	public readonly Dictionary<int, (int Sound, int Material)> Zones = new();
	/// <summary>What of it touches the world in a movement, as materials of the grid: AIHitWall, and the Echo's FootPlantLeft and FootPlantRight.</summary>
	public readonly Dictionary<string, int> Moves = new();
	/// <summary>What it shoots with, if it does, and how: so many bullets at once by the distance, which of them are meant to hit, how long it waits.</summary>
	public Gun Gun; public EbxObject Fire;
	/// <summary>After so many shots it reloads (a CountDownEntity in AIRanged counts them).</summary>
	public int Magazine = 20;
	/// <summary>What a projection looks like; null for people.</summary>
	public EchoLook Echo;
	/// <summary>What parts of its outfit are replaced with once less than so much is left of them.</summary>
	public readonly List<(string Mesh, uint Variation)> Cracks = new(); public float CracksAt = 90;
	/// <summary>What it wears that can break.</summary>
	public List<Worn> Worn = new();
	/// <summary>The lamps on its helmet.</summary>
	public List<LampFlare> Lamps = new();
	/// <summary>How far a blow sends it: 0 a step, 1 a few, 2 a long way (StumbleMap). A Sentinel gives no more than a step unless it comes from behind.</summary>
	public int StumbleOf( int attack, bool behind ) => stumbles.TryGetValue( (attack, behind), out int far ) ? far : behind ? stumblesElseBehind : stumblesElse;
	/// <summary>After so many blows of the same class it no longer gives way to them (MaxBRepitions and so on). No limit for those without a class.</summary>
	public int Endures( int attack ) => classes.TryGetValue( attack, out var of ) && repeats.TryGetValue( of, out int most ) ? most : int.MaxValue;
	public string ClassOf( int attack ) => classes.GetValueOrDefault( attack ) ?? "";

	void ReadStumbles( EbxPartition p, EbxObject health )
	{
		int I( EbxObject o, string n, int otherwise ) => o[n] is { } v ? Convert.ToInt32( v ) : otherwise; EbxObject Item( object v ) => v as EbxObject ?? p.Resolve( v );
		(stumblesElse, stumblesElseBehind) = (I( health, "DefaultStumbleType", 1 ), I( health, "DefaultBehindStumbleType", 2 )); FedUp = I( health, "FedUpStumbleType", 1 ); ForgetsBlows = health["RepititionCountResetInterval"] is { } t ? Convert.ToSingle( t ) : 5;
		foreach ( var of in health.List( "StumbleMap" ).Select( Item ) ) foreach ( var d in of?.List( "DamageTypes" ).Select( Item ) ?? [] ) { int far = I( of, "StumbleType", 1 ), attack = I( d, "Value", -1 ); if ( d.Get<bool>( "AttackIsFromBehind" ) ) stumbles[(attack, true)] = far; if ( d.Get<bool>( "AttackIsFromFront" ) ) stumbles[(attack, false)] = far; }
		foreach ( var d in health.List( "DamageMap" ).Select( Item ) ) if ( d is not null ) classes[I( d, "Value", -1 )] = d["Category"]?.ToString() is { } c ? c[(c.LastIndexOf( '_' ) + 1)..] : "";
		foreach ( var of in new[] { "A", "B", "C", "D" } ) repeats[of] = I( health, $"Max{of}Repitions", int.MaxValue );
		// the damage maps (AI_MAP "HP per hit"): each entry by its Value, the damage type (FutureDamage.DamageType = Faith's situation)
		foreach ( var map in new[] { "DamageMap", "InFlowDamageMap", "PowerAttackDamageMap", "PowerAttackAndFlowDamageMap" } )
			damageMaps[map] = health.List( map ).Select( Item ).Where( d => d is not null ).Select( d => (I( d, "Value", -1 ), Hp( d["DamageFlowAttack"] ), Hp( d["DamageMoveEnemyAttack"] ), Hp( d["DamageComboAttack"] )) ).ToList();
		if ( Item( health["DefaultDamageMap"] ) is { } def ) defaultDamage = (Hp( def["DamageFlowAttack"] ), Hp( def["DamageMoveEnemyAttack"] ), Hp( def["DamageComboAttack"] ));
	}

	/// <summary>DamageEffect (DE_NoDamage ... DE_InstaGib) in HP (0x143984D80): 0, 1, 2, 3, 4, 5, 6, 8, 10, and 1000 for InstaGib.</summary>
	static float Hp( object effect ) => effect?.ToString() switch { "DE_OneHP" => 1, "DE_TwoHP" => 2, "DE_ThreeHP" => 3, "DE_FourHP" => 4, "DE_FiveHP" => 5, "DE_SixHP" => 6, "DE_EightHP" => 8, "DE_TenHP" => 10, "DE_InstaGib" => 1000, _ => 0 };
	readonly Dictionary<string, List<(int Value, float Flow, float Move, float Combo)>> damageMaps = new(); (float Flow, float Move, float Combo) defaultDamage;

	/// <summary>
	/// HP one of Faith's paired attacks takes (AI health slot 47 = 0x143980DB0 by AI_MAP): the entry for the damage type from the maps in the
	/// game's order - power and flow: PowerAttackAndFlowDamageMap, PowerAttackDamageMap, default; power: PowerAttackDamageMap, default; in
	/// flow: InFlowDamageMap, DamageMap, default; else DamageMap, default - and of it the hit kind's effect (0 flow attack, 1 move attack,
	/// 2 combo). The positional-advantage increase (PositionalAdvantageUnlock) is not applied (that unlock's source is not traced).
	/// </summary>
	public float MeleeHp( int damageType, int hitKind, bool power, bool inFlow )
	{
		var order = power && inFlow ? new[] { "PowerAttackAndFlowDamageMap", "PowerAttackDamageMap" } : power ? new[] { "PowerAttackDamageMap" } : inFlow ? new[] { "InFlowDamageMap", "DamageMap" } : new[] { "DamageMap" };
		var e = order.Select( m => damageMaps.GetValueOrDefault( m )?.FirstOrDefault( d => d.Value == damageType ) ).FirstOrDefault( d => d is { Value: >= 0 } && d.Value.Value == damageType );
		var (flow, move, combo) = e is { } x ? (x.Flow, x.Move, x.Combo) : defaultDamage;
		return hitKind switch { 0 => flow, 1 => move, 2 => combo, _ => 0 };
	}

	static readonly Guid StrikeReach = new( "cc18d846-7df2-c771-0000-000000000000" ), StrikeCone = new( "70b08670-9eaa-42da-0000-000000000000" ), Archetypes = new( "16911c36-7496-7e88-0000-000000000000" ), WeaponTypes = new( "e5c80868-1e3e-6494-0000-000000000000" );
	const string Templates = "characters/spawntemplates/enemy/spawntemplate_";
	public static IEnumerable<string> All( FrostbiteFileSystem fs ) => fs.Ebx.Keys.Where( k => k.StartsWith( Templates, StringComparison.OrdinalIgnoreCase ) );

	/// <summary>What livery each part of the body comes in: the hash of an object variation's name, 0 for its own.</summary>
	public readonly List<uint> Liveries = new();

	/// <summary>
	/// What an unlock puts on somebody: the mesh of a blueprint, or a mesh and one of its variations, as with the protector's bare head
	/// (read as nothing until 2026-12-17: he had only eyes and teeth).
	/// </summary>
	public static (string Mesh, uint Variation)? Garment( FrostbiteFileSystem fs, EbxPartition unlock )
	{
		string Name( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		if ( unlock?.Root?["OutObjectBlueprint"] is not { } what ) return null;
		if ( Name( what ) is { } blueprint ) return Blueprints.Resolve( fs, blueprint )?.MeshName is { } mesh ? (mesh, 0u) : null;
		if ( unlock.Resolve( what ) is not { Type: "MeshAndVariationPair" } pair || Name( pair["MeshAsset"] ) is not { } bare ) return null;
		return (bare, Name( pair["Variation"] ) is { } livery ? ShaderDatabase.HashName( livery ) : 0);
	}

	/// <summary>The skinned meshes a character is put together from (PamCustomizeCharacterData): customization, unlocks, meshes.</summary>
	public static List<(string Mesh, uint Variation)> Wears( FrostbiteFileSystem fs, string customization )
	{
		var parts = new List<(string Mesh, uint Variation)>();
		foreach ( var group in fs.ReadEbx( customization )?.Root?.List( "VisualGroups" ).OfType<EbxObject>() ?? [] )
			foreach ( var unlock in group.List( "Visual" ) )
				if ( unlock is EbxPointer { Kind: EbxPointerKind.External } u && fs.EbxByGuid.TryGetValue( u.FileGuid, out var name ) && Garment( fs, fs.ReadEbx( name ) ) is { } part && parts.All( p => p.Mesh != part.Mesh ) ) parts.Add( part );
		return parts;
	}

	public static EnemyKind Read( FrostbiteFileSystem fs, string template )
	{
		string Name( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		var t = fs.ReadEbx( template ); if ( t?.Root is null || t.Resolve( t.Root["AISpecialization"] )?.Kinds is not { } kinds ) return null;
		// A gunman who is given a baton stands in one cutscene only, and a gunman's mind can do nothing with it. He gets a Protector's, and moves as they do
		// (ours, the user's wish 2026-12-17).
		if ( Array.IndexOf( kinds, "AIRanged" ) >= 0 && Name( t.Root["WeaponBlueprint"] )?.EndsWith( "/wepbp_baton", StringComparison.OrdinalIgnoreCase ) == true && fs.ReadEbx( Templates + "aimelee_protector" ) is { Root: not null } guard && guard.Resolve( guard.Root["AISpecialization"] )?.Kinds is { } melee ) kinds = melee;
		string type = kinds[0];
		// the spawners in the levels say which of the three it is put together from; here it is by its type
		var p = fs.ReadEbx( type == "AIMelee_Echo" ? "characters/aimelee/aimelee_echo" : Array.IndexOf( kinds, "AIRanged" ) >= 0 ? "characters/airanged/airanged" : "characters/aimelee/aimelee" ); if ( p is null ) return null;
		var kind = new EnemyKind { Template = template, Type = type, Title = type[(type.IndexOf( '_' ) + 1)..], Kinds = kinds, Brain = AiBrain.Read( p, kinds ) };

		if ( Name( t.Root["CustomizeCharacterData"] ) is { } look ) foreach ( var (mesh, livery) in Wears( fs, look ) ) { kind.Body.Add( mesh ); kind.Liveries.Add( livery ); }
		// the one that has the whole body first: it is the one that is animated, and that is seen before any other
		if ( kind.Body.FindIndex( b => b.Contains( "fullbody", StringComparison.OrdinalIgnoreCase ) ) is > 0 and var whole ) { (kind.Body[0], kind.Body[whole]) = (kind.Body[whole], kind.Body[0]); (kind.Liveries[0], kind.Liveries[whole]) = (kind.Liveries[whole], kind.Liveries[0]); }
		if ( Name( t.Root["CustomizeCharacterData"] ) is { } wears ) (kind.Worn, kind.Lamps) = (Frostbite3.Formats.Worn.Read( fs, wears ), LampFlare.Worn( fs, wears ));
		if ( Name( t.Root["WeaponBlueprint"] ) is { } weapon && fs.ReadEbx( weapon ) is { } w ) kind.Weapon = w.Objects.Select( o => o?.Type == "PamCharacterWeaponEntityData" ? Name( o["Mesh"] ) : null ).FirstOrDefault( m => m is not null );

		// the short-sighted gunman stands in groups of the streets that are set to Easy (pf_ambaigroup01): by the normal numbers he would see nothing at all
		string sees = template.Contains( "lowsense", StringComparison.OrdinalIgnoreCase ) ? "Easy" : "Normal";
		EbxObject Shared( string part, string difficulty = "Normal" ) { if ( p.Objects.FirstOrDefault( o => o?.Type == part ) is not { } o || Name( o["Settings"] ) is not { } s || fs.ReadEbx( s ) is not { } set ) return null; return AiBrain.Pick( set, set.Root.List( "Settings" ), kinds, difficulty ); }
		kind.Sensing = p.Objects.FirstOrDefault( o => o?.Type == "PamAISensingManagerData" ); kind.Melee = Shared( "PamAIMeleeManagerData" );
		if ( Shared( "PamAISensingManagerData", sees ) is { } range ) (kind.IdleRange, kind.CombatRange) = (range.Get<float>( "RangeModifierFactor_Idle", 1 ), range.Get<float>( "RangeModifierFactor_Combat", 1 ));
		if ( p.Objects.FirstOrDefault( o => o?.Type == "PamAIHealthComponentData" )?["TimeForCorpse"] is { } corpse ) kind.TimeForCorpse = Convert.ToSingle( corpse );
		int frozen = 1579677118, keyframed = EbxReader.Hash( "SetKeyframed" );
		kind.CorpseKeyframed = p.Root.List( "EventConnections" ).OfType<EbxObject>().Any( c => Convert.ToInt32( (c["SourceEvent"] as EbxObject)?["Id"] ?? 0 ) == frozen && Convert.ToInt32( (c["TargetEvent"] as EbxObject)?["Id"] ?? 0 ) == keyframed
			&& p.Resolve( (c["Target"] as EbxObject)?["Value"] ?? c["Target"] )?.Type == "EACharacterPhysicsComponentData" );
		if ( Shared( "PamAIHealthComponentData" ) is { } health )
		{
			kind.Health = health["BaseHealth"] is { } h ? Convert.ToSingle( h ) : 10; var all = fs.ReadEbx( Name( p.Objects.First( o => o?.Type == "PamAIHealthComponentData" )["Settings"] ) ); kind.ReadStumbles( all, health );
			foreach ( var state in health.List( "AnimationSettings" ).Select( all.Resolve ) ) if ( state?.Type == "WriteFloatGameState" && state.Get<EbxObject>( "GameState" )?["AssetGuid"] is Guid which ) kind.States[which] = Convert.ToSingle( state["Value"] );
		}
		// what a blow on each part of the body sounds like and is made of, and what comes off it when it hits a wall; the number of a
		// material is in the third byte
		foreach ( var zone in p.Objects.FirstOrDefault( o => o?.Type == "PamImpactMaterialComponentData" )?.List( "ZoneMaterialMappings" ).OfType<EbxObject>() ?? [] ) kind.Zones[Convert.ToInt32( zone["ImpactZone"] )] = (Convert.ToInt32( zone["SoundMaterial"] ), Grid( zone["EffectMaterial"] ));
		foreach ( var move in p.Objects.FirstOrDefault( o => o?.Type == "PamMovementImpactEffectEntityData" )?.List( "EffectDatas" ).OfType<EbxObject>() ?? [] ) kind.Moves[move["ImpactName"]?.ToString() ?? ""] = Grid( move["Material"] );
		// what it wears has a say in both: a helmet sounds like one, and how far it strikes is down there as well
		if ( Name( t.Root["CustomizeCharacterData"] ) is { } dress && fs.ReadEbx( dress ) is { Root: { } worn } d )
		{
			foreach ( var state1 in worn.List( "BreakableVisualUnlocks" ).OfType<EbxObject>().SelectMany( b => b.List( "HealthRanges" ) ).OfType<EbxObject>() ) if ( Convert.ToSingle( state1["MinPercentage"] ?? 0f ) <= 0 && Name( state1["VisualUnlock"] ) is { } unlock && Garment( fs, fs.ReadEbx( unlock ) ) is { Variation: not 0 } part ) { kind.Cracks.Add( part ); kind.CracksAt = Convert.ToSingle( state1["MaxPercentage"] ?? 90f ); }
			if ( worn.List( "LightAttachments" ).OfType<EbxObject>().FirstOrDefault() is { } light && d.Resolve( light["LightEntity"] ) is { Type: "PbrSpotLightEntityData" } spot )
				kind.Headlamp = new( unchecked( (uint)Convert.ToInt64( light["BoneID"] ) ), LampFlare.OnHelmet( FxRecipe.ToVec3( light["Offset"] ) ), FxRecipe.ToVec3( light["RotationalOffset"] ), FxRecipe.ToVec3( spot["Color"] ), spot.Get<float>( "Intensity" ), spot.Get<float>( "AttenuationRadius" ), spot.Get<float>( "OuterAngle" ) );
			foreach ( var zone in worn.List( "ImpactZoneMappings" ).OfType<EbxObject>() ) kind.Zones[Convert.ToInt32( zone["ImpactZone"] )] = (Convert.ToInt32( zone["SoundMaterial"] ), Grid( zone["EffectMaterial"] ));
			foreach ( var state in worn.List( "AntGameStates" ).Select( d.Resolve ) ) if ( state?.Type == "WriteFloatGameState" && state.Get<EbxObject>( "GameState" )?["AssetGuid"] is Guid id ) { float v = Convert.ToSingle( state["Value"] ); if ( id == StrikeReach ) kind.Reach = v; else if ( id == StrikeCone ) kind.Cone = v * 180 / MathF.PI; }
			foreach ( var state in worn.List( "AntGameStates" ).Select( d.Resolve ) ) if ( state?.Type == "WriteEnumerationGameState" && state.Get<EbxObject>( "GameState" )?["AssetGuid"] is Guid id && id == Archetypes ) kind.Archetype = Convert.ToInt32( state["Value"] );
			foreach ( var state in worn.List( "AntGameStates" ).Select( d.Resolve ) ) if ( state?.Type == "WriteEnumerationGameState" && state.Get<EbxObject>( "GameState" )?["AssetGuid"] is Guid id && id == WeaponTypes ) kind.WeaponType = Convert.ToInt32( state["Value"] );
		}
		static int Grid( object material ) => (material as EbxObject)?["Packed"] is { } packed ? (int)(Convert.ToInt64( packed ) >> 16 & 255) : 0;
		kind.Echo = EchoLook.Read( fs, p );
		if ( Name( t.Root["WeaponBlueprint"] ) is { } arm ) kind.Gun = Gun.Read( fs, arm ); kind.Fire = Shared( "PamAIFireManagerData" ) ?? new EbxObject();
		if ( p.Objects.FirstOrDefault( o => o?.Type == "CountDownEntityData" )?["StartValue"] is { } shots ) kind.Magazine = Convert.ToInt32( shots );
		if ( t.Root["HealthOverride"] is { } own && Convert.ToSingle( own ) > 0 ) kind.Health = Convert.ToSingle( own );
		return kind;
	}
}
