using System;
using System.Collections.Generic;
using System.Linq;
using Matrix4x4 = System.Numerics.Matrix4x4;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>What a gun is and does, as its blueprint has it (PamCharacterWeaponBlueprint, BulletEntityData).</summary>
public sealed class Gun
{
	/// <summary>Its sound, and the effects at the barrel and behind the bullet.</summary>
	public string Sound, Muzzle, Trail, FlyBy;
	/// <summary>The end of the barrel, from the weapon's own root; its upward axis is the way the shot goes.</summary>
	public Matrix4x4 Barrel = Matrix4x4.Identity;
	/// <summary>Seconds from one shot to the next of a burst.</summary>
	public float Every = 0.08f;
	/// <summary>Metres a second, and seconds until it is gone.</summary>
	public float Speed = 150, Lives = 1.5f;
	/// <summary>What it does up close and far off, and where the one ends and the other begins, in metres.</summary>
	public float Near = 20, Far = 2, NearTo = 2, FarFrom = 30;
	/// <summary>It is heard passing within so many metres, and pushes what is loose so hard.</summary>
	public float FlyByWithin = 10, Push = 50;
	/// <summary>What the bullet is in the material grid.</summary>
	public int Material;
	/// <summary>How much higher or lower each shot sounds.</summary>
	public float PitchFrom = 1, PitchTo = 1;
	/// <summary>The light on it.</summary>
	public List<LampFlare> Lamps = new();

	public float DamageAt( float metres ) => Near + (Far - Near) * Math.Clamp( (metres - NearTo) / MathF.Max( FarFrom - NearTo, 0.01f ), 0, 1 );

	public static Gun Read( FrostbiteFileSystem fs, string blueprint )
	{
		if ( fs.ReadEbx( blueprint ) is not { Root: not null } p || p.Objects.FirstOrDefault( o => o?.Type == "BulletEntityData" ) is not { } bullet ) return null;
		string Named( EbxPartition of, object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		float F( EbxObject o, string n, float otherwise ) => o?[n] is { } v ? Convert.ToSingle( v ) : otherwise;
		var g = new Gun { Speed = F( bullet, "InitialSpeed", 150 ), Lives = F( bullet, "TimeToLive", 1.5f ), Near = F( bullet, "StartDamage", 20 ), Far = F( bullet, "EndDamage", 2 ), NearTo = F( bullet, "DamageFalloffStartDistance", 2 ), FarFrom = F( bullet, "DamageFalloffEndDistance", 30 ), FlyByWithin = F( bullet, "FlyBySoundRadius", 10 ), Push = F( bullet, "ImpactImpulse", 0 ), Trail = Named( p, bullet["TrailEffect"] ), FlyBy = Named( p, bullet["FlyBySound"] ) };
		g.Material = (bullet["MaterialPair"] as EbxObject)?["Packed"] is { } packed ? (int)(Convert.ToInt64( packed ) >> 16 & 255) : 0;
		if ( p.Objects.FirstOrDefault( o => o?.Type == "EffectComponentData" ) is { } fire ) { g.Muzzle = Named( p, fire["Effect"] ); if ( fire["Transform"] is EbxObject t ) g.Barrel = At( t ); }
		if ( p.Objects.FirstOrDefault( o => o?.Type == "LensFlareComponentData" ) is { } lamp && LampFlare.Read( fs, p.Resolve( lamp["LensFlare"] ) ) is { } flare ) { if ( lamp["Transform"] is EbxObject where ) flare.Offset = FxRecipe.ToVec3( where["trans"] ); g.Lamps.Add( flare ); }
		g.Sound = Named( p, p.Objects.FirstOrDefault( o => o?.Type == "SoundEntityData" )?["Sound"] );
		if ( p.Objects.FirstOrDefault( o => o?.Type == "RandomFloatEntityData" && F( o, "Min", 0 ) > 0 ) is { } pitch ) (g.PitchFrom, g.PitchTo) = (F( pitch, "Min", 1 ), F( pitch, "Max", 1 ));
		// the pattern it fires in is a loop of so many thousandths of a second with one shot in it
		if ( p.Objects.Where( o => o?.Type == "LogicPrefabReferenceObjectData" ).Select( o => Named( p, o["Blueprint"] ) ).Where( n => n is not null ).Select( fs.ReadEbx ).SelectMany( l => l?.Objects ?? [] ).FirstOrDefault( o => o?.Type == "SequenceEntityData" ) is { } loop ) g.Every = F( loop, "SequenceLength", 80 ) / 1000;
		return g;
	}

	internal static Matrix4x4 At( EbxObject t )
	{
		var (x, y, z, at) = (FxRecipe.ToVec3( t["right"] ), FxRecipe.ToVec3( t["up"] ), FxRecipe.ToVec3( t["forward"] ), FxRecipe.ToVec3( t["trans"] )); return new( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, at.X, at.Y, at.Z, 1 );
	}
}

/// <summary>What holds for all of them together (PamAICoordinatorData): how many may attack at once, and how badly they aim at somebody who moves well.</summary>
public sealed class AiCoordinator
{
	/// <summary>So many may strike at the same time, and so many seconds go by before such a ticket is given out again.</summary>
	public int MeleeTickets = 2; public float MeleeCooldown = 3;
	/// <summary>The same for getting ready to attack (PrepareAttackSettings: the Shock Protector's charge), which three hundred may at a time.</summary>
	public int PrepareTickets = 300; public float PrepareCooldown = 3;
	/// <summary>How many think in one frame (AIsToUpdatePerTick; 0, as the game has it: all of them).</summary>
	public int PerTick;

	/// <summary>
	/// Who counts as up close to whom they fight, and as near (PamAICombatCoordinatorData: CQRange and CQRangeY, NearRange and NearRangeY, metres); the
	/// ring they spread out on while another one strikes (IdealRepositionRadius), how far from it one still tries (MaximumDistanceToAttemptToReposition),
	/// and how far apart two of them stand at least (MinimumRepositionEntitySeparation).
	/// </summary>
	public float CloseRange = 4, CloseRangeY = 2, NearRange = 3, NearRangeY = 3, Ring = 4, RingTries = 10, Apart = 1;

	/// <summary>
	/// What holds for a group (PamAIGroupData): whether they tell each other what they sense, after how long, how long what is told is kept, whether the death
	/// of one tells the others where whoever did it is, how many of them run, jog and walk at once, how many may shoot at the same one, and how long before
	/// they first attack. The game's levels put each group down; whoever is put into a world of s&amp;box has the most common settings of the game's 135
	/// groups (pf_ambaigroup01: all share at once, keep one second, a death alerts all, 32 of each pace, two may shoot).
	/// </summary>
	public sealed class Group { public bool Shares = true, AlertedByDeath = true; public float Delay, Keep; public int Runners = 32, Joggers = 32, Walkers = 32, FireTokens = 2; public float FirstAttack; /** PlayFastDeploy (-> AI.FastDeploy_Bool, 0x143936780), PlayFinishingAnimation, DieOfInactivity (-> the Suicide state, 0x1439A4C20): all off in the city's own groups. */ public bool FastDeploy, Finisher, DiesOfInactivity; }
	public Group Groups = new();

	/// <summary>The moves of Faith's that throw their aim, by the game's names for them, for how long, and how often that works. For blows the kind comes after a colon (EnemyKind).</summary>
	public readonly Dictionary<string, (float For, float Every)> Penalties = new();

	/// <summary>MovementSystem.MoveEnum of the animation package, in its order.</summary>
	static readonly string[] Moves = "Default Walk Jump Vault WallClimb Grab Slide Coil Wallrun IntoGrab MagropePullDown Pipe BalanceWalk Swing BalanceTurned StandIdle SkillRoll UncontrolledSlide Hang Crouch MeleeFlowAttack SwingAround Springboard MagropePullUp HeavyLanding MagropeSwing MeleeMoveAttack MeleeComboAttack StopAtLedge Zipline Dash DoorBarge".Split( ' ' );

	public static AiCoordinator Read( FrostbiteFileSystem fs )
	{
		var c = new AiCoordinator(); var all = fs.ReadEbx( "gameplay/spawners/pf_aicoordinators" ); if ( all?.Objects.FirstOrDefault( o => o?.Type == "PamAICoordinatorData" ) is not { } data ) return c; float F( EbxObject o, string n ) => o?[n] is { } v ? Convert.ToSingle( v ) : 0;
		EbxObject Normal( string list ) => (data[list] as EbxObject)?.List( "Settings" ).OfType<EbxObject>().FirstOrDefault( s => s["Difficulty"]?.ToString().EndsWith( "Normal" ) == true );
		if ( Normal( "MeleeAttackSettings" ) is { } melee ) (c.MeleeTickets, c.MeleeCooldown) = ((int)F( melee, "MaxTicketCount" ), F( melee, "TicketCooldown" ));
		if ( Normal( "PrepareAttackSettings" ) is { } prepare ) (c.PrepareTickets, c.PrepareCooldown) = ((int)F( prepare, "MaxTicketCount" ), F( prepare, "TicketCooldown" ));
		c.PerTick = (int)F( data, "AIsToUpdatePerTick" );
		if ( all.Objects.FirstOrDefault( o => o?.Type == "PamAICombatCoordinatorData" ) is { } combat )
			(c.CloseRange, c.CloseRangeY, c.NearRange, c.NearRangeY, c.Ring, c.RingTries, c.Apart) = (F( combat, "CQRange" ), F( combat, "CQRangeY" ), F( combat, "NearRange" ), F( combat, "NearRangeY" ), F( combat, "IdealRepositionRadius" ), F( combat, "MaximumDistanceToAttemptToReposition" ), F( combat, "MinimumRepositionEntitySeparation" ));
		if ( fs.ReadEbx( "gameplay/mission/opportunitymission/pf_ambaigroup01" )?.Objects.FirstOrDefault( o => o?.Type == "PamAIGroupData" ) is { } g )
		{
			var pace = g["CombatSpeedDistribution"] as EbxObject;
			c.Groups = new Group { Shares = g["SensesSharing"]?.ToString().EndsWith( "ShareAll" ) == true, AlertedByDeath = g.Get<bool>( "AlertGroupOnMemberKilled" ), Delay = F( g, "DelaySharedSensingTime" ), Keep = F( g, "KeepSensingTime" ), Runners = (int)F( pace, "SimultaniousRunners" ), Joggers = (int)F( pace, "SimultaniousJoggers" ), Walkers = (int)F( pace, "SimultaniousWalkers" ), FireTokens = (int)F( g, "FireTokensCount" ), FirstAttack = F( g, "InitialAttackDelay" ), FastDeploy = g.Get<bool>( "PlayFastDeploy" ), Finisher = g.Get<bool>( "PlayFinishingAnimation" ), DiesOfInactivity = g.Get<bool>( "DieOfInactivity" ) };
		}
		foreach ( var p in data.List( "AimingPenalties" ).OfType<EbxObject>() )
		{
			int move = (p["Move"] as EbxObject)?["Value"] is { } v ? Convert.ToInt32( v ) : -1; string name = move >= 0 && move < Moves.Length ? Moves[move] : ""; if ( (p["DamageType"] as EbxObject)?["Value"] is { } sort && Convert.ToInt32( sort ) is >= 0 and var blow ) name += ":" + blow; var was = c.Penalties.GetValueOrDefault( name );
			if ( F( p, "TimePenalty" ) > was.For ) c.Penalties[name] = (F( p, "TimePenalty" ), F( p, "MinTimeBetweenUses" ));
		}
		return c;
	}
}
