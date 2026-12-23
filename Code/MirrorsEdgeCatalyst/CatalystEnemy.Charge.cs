using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The Shock Protector's glove. Before he strikes he has to charge it (the ticket to charge, of which there are three hundred, so all of them may),
// and waits for that; with it charged he goes for somebody. What is seen and heard of it is wired up in the game's files (aimelee, PF_AICripplerLogic): sparks
// and lightning from the moment he begins, a discharge when he hits, a flash when he misses, and nothing more once he is dead.
public sealed partial class CatalystEnemy
{
	const int Charging = 1, Charged = 2;
	/// <summary>0 nothing, 1 it is being charged, 2 it is.</summary>
	[Sync( SyncFlags.FromHost )] public int Charge { get; set; }
	TimeUntil chargedIn; int shownCharge; readonly List<CatalystEffects.Playing> glows = new(); FrostbiteOneShots.Shot hums;

	/// <summary>Seconds it takes, each time anew (the RandomFloat behind the logic's duration).</summary>
	const float ChargesLeast = 2, ChargesMost = 3;

	/// <summary>It begins to charge (ChargeCrippler's enter: event StartCharging to its glove's logic, whose random delay is the time it takes).</summary>
	void Charges() { if ( Charge == 0 ) { Charge = Charging; chargedIn = Game.Random.Float( ChargesLeast, ChargesMost ); } }
	/// <summary>Every frame: a charge that is ready ends whatever it waited in, so that its tree finds it charged.</summary>
	void ChargeTick() { if ( Charge == Charging && chargedIn ) { Charge = Charged; Rethink(); } }
	/// <summary>It is knocked out of it, or there is nobody left to charge it for.</summary>
	void Uncharge() { if ( Charge != 0 ) { Charge = 0; charged = Time.Now; } }

	void Hits( Vector3 at ) { if ( Charge == Charged ) { Charge = 0; charged = Time.Now; Discharges( true, at ); } }
	void Misses() { if ( Charge == Charged ) { Charge = 0; charged = Time.Now; Discharges( false, default ); } }

	const string Crippler = "fx/weapons/crippler/fx_crippler_", ChargeUp = "sound/weapons/shared_content/electric_chargeup", Bang = "sound/weapons/taser_shotgun_01";
	Func<Transform?> At( string bone ) { var r = Renderer; var b = r.Model?.Bones.GetBone( bone ); return () => r.IsValid() && b is not null && r.TryGetBoneTransform( b, out var t ) ? t : null; }

	[Rpc.Broadcast( NetFlags.HostOnly )]
	void Discharges( bool hit, Vector3 at )
	{
		Dims(); shownCharge = 0; if ( heardOf is null || Application.IsHeadless || !Renderer.IsValid() ) return;
		Scene.GetSystem<CatalystEffects>()?.Follow( heardOf, Crippler + (hit ? "discharge" : "muzzleflash"), Glove );
		Ears?.Play( heardOf, Bang, SoundGraph.Id( "Fire" ), From( "RightHand" ) );
	}
	/// <summary>Where the weapon would be, turned as he is and not as his hand is (TransformBuilder in the glove's logic).</summary>
	Transform? Glove() => At( "Wep_Root" )() is { } hand ? new Transform( hand.Position, WorldRotation ) : null;
	/// <summary>He is dead: what there was of it goes out, and a charge that was ready goes off.</summary>
	void Bursts()
	{
		bool ready = shownCharge == Charged || Charge == Charged; Dims(); shownCharge = 0; if ( !ready || heardOf is null || Application.IsHeadless || !Renderer.IsValid() || Glove() is not { } at ) return;
		Scene.GetSystem<CatalystEffects>()?.Follow( heardOf, Crippler + "muzzleflash", () => at );
	}
	void Dims() { foreach ( var g in glows ) g?.Stop(); glows.Clear(); hums?.Stop(); hums = null; }

	/// <summary>On every machine, as soon as it is known there.</summary>
	void Glows()
	{
		if ( shownCharge == Charge || heardOf is null ) return; int was = shownCharge; shownCharge = Charge; if ( Charge == 0 ) { Dims(); return; } if ( was != 0 ) return; var effects = Scene.GetSystem<CatalystEffects>(); if ( effects is null ) return;
		glows.Add( effects.Follow( heardOf, Crippler + "charge", At( "Wep_Root" ) ) ); glows.Add( effects.Follow( heardOf, Crippler + "charged", At( "RightHand" ) ) ); hums = Ears?.Play( heardOf, ChargeUp, SoundGraph.Start, From( "RightHand" ) );
	}
}
