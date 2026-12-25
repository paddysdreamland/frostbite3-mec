using System;
using System.Linq;
using Sandbox;

using Frostbite3.Base;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith and Catalyst's doors, from the game's data and code (read 2026-12-25; reference/doors/DOOR_MAP.md):
// - the FaithLayer node looks for a door all the time (Query.FindDoor): one that is shut and not being shut, whose hinge is 0..4 m ahead of her, at
//   most 1 m to a side and between 1.5 m below and 1 m above her, and that she faces within 45 degrees: from behind it with its hinge on her left, or
//   from in front of it with its hinge on her right, unless the door's logic writes that side off (a one-way door).
// - while one of the four buttons goes down (Prop.Interaction.Type, kernel a0350800: use 1, barge 2, the attacks 3 and 4) Query.InteractWithDoor
//   looks along a ray from half a metre above her feet to the middle of the leaf; with nothing between, the door goes into its OpenDoor node, which
//   takes a pair out of DoorDatabase (opened, barged, kicked; by side), and calls her in as its slave (the PropSlave node).
// - the pair moves her: onto her place against the door within its first ticks, there held, along her half's own way (PairStep, as with an enemy).
// Not built: out of a hang, a line, a wall, a vault or a coil (the game's node covers those too).
public sealed partial class CatalystFaithMode
{
	/// <summary>The door of the pair she is in.</summary>
	PamAntDrivenMeshPartsEntity pairDoor; string doorNote = "-";
	bool UsePressed => held.Use && !heldBefore.Use;

	/// <summary>A button at a door: the PropSlave node, from her floor or out of a jump or fall. True: she is in it.</summary>
	bool BeginDoor( Vector3 here )
	{
		int button = UsePressed ? AntDoor.Use : DashPressed ? AntDoor.Barge : LightPressed ? AntDoor.AttackLight : HeavyPressed ? AntDoor.AttackHeavy : 0;
		if ( button == 0 || pair is not null || rail != Rails.None || bar is not null || zip != Zips.None || around is not null || hang != Hangs.None || vault is not null || wall is not null || wallMove != WallMoves.None || springboarding || coiled || slip != Slips.None ) return false;
		if ( FindDoor( here, out bool left ) is not { } door ) return false;
		// an enemy to strike comes first (ours: which of the two nodes the game asks first is not read)
		if ( button >= AntDoor.AttackHeavy && MeleeTarget( here ) is not null ) return false;
		if ( door.MoveFor( left, button ) is not { Pair: { SlavePath: { Length: > 1 } } p } move || FaithPoses.Sequence( p.Key + "_Slave" ) is not { } half ) { doorNote = $"no half for {(left ? "left" : "right")} {button}"; return false; }
		airborne = false; arc = null; meant = null; airSeq = null; falls = false; crouchJumpOn = null; deathFall = 0; landPrepare = 0; prepareTick = 0; preparePhase = 0; prepareTicksToLand = 0;
		ducks = Ducks.None; slideToCrouchTick = -1; dashing = Dashes.None; dashSeq = null;
		StartPair( p, half, 0, here ); pairDoor = door; currentMove = 31;   // her half's CurrentMove tag
		door.Do( move ); doorNote = $"{move.Name} from {(door.Space.Position - here).Length / Metre:0.00} m";
		return true;
	}

	/// <summary>Query.FindDoor and Query.InteractWithDoor for where she stands and faces.</summary>
	PamAntDrivenMeshPartsEntity FindDoor( Vector3 here, out bool left )
	{
		var faces = Rotation.FromYaw( BodyYaw() ); left = false; PamAntDrivenMeshPartsEntity best = null; float near = float.MaxValue;
		foreach ( var door in Scene.GetAllComponents<PamAntDrivenMeshPartsEntity>() )
		{
			var to = faces.Inverse * (door.Space.Position - here) / Metre; if ( to.x is < 0 or > 4 || MathF.Abs( to.y ) > 1 || to.z is < -1.5f or > 1 || to.x > near ) continue;
			if ( !door.Opens( here, out bool from ) || Vector3.Dot( faces.Forward, door.Space.Rotation.Forward ) * (from ? 1 : -1) < 0.7071f ) continue;
			var tr = Scene.Trace.Ray( here + Vector3.Up * 0.5f * Metre, door.Middle( 1 ) ).IgnoreGameObjectHierarchy( GameObject.Root ).IgnoreGameObjectHierarchy( door.GameObject ).WithoutTags( "trigger", "water", "npc", "player" ).Run();
			if ( tr.Hit ) { doorNote = $"{tr.GameObject?.Name} in the way"; continue; }
			(best, left, near) = (door, from, to.x);
		}
		return best;
	}
}
