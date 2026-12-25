using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox;

using Frostbite3.Base;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// One of Catalyst's doors: a leaf whose mesh the game's animation moves (PamAntDrivenMeshPartsEntity), with the door's own logic beside it
/// (gameplay/interactive/door/pf_doorlogic). It hangs shut until somebody makes it do one of the moves the game has for it (opened, barged or
/// kicked, from either side), then its leaf follows that move's clip, and it stays open until something tells it to shut
/// (<see cref="ForceClose"/>). Some doors open from one side only. The clips turn a second joint too, where the handle is (PropJointHir2, up to 35
/// degrees), but in the game the handle keeps still on the leaf, and so it does here.
///
/// Who does it is not the door's affair: Faith asks it in CatalystFaith.Doors.cs, anybody else in Code/Compat/Sbox. Every player has a city of
/// their own that no host knows of, so each machine moves its own leaf and tells the others which one by where it hangs, the one thing that is
/// the same for everybody.
/// </summary>
[Alias( "Catalyst.CatalystDoor", "Frostbite3.MirrorsEdgeCatalyst.CatalystDoor" )]
public sealed partial class PamAntDrivenMeshPartsEntity : Component
{
	const float Metre = MeshSetModelLoader.MetresToUnits;

	/// <summary>The nodes of the game's flow for it (Door.Master).</summary>
	public enum States { IsClosed, OpenDoor, IsOpen, ForceCloseDoor }

	/// <summary>The yaw from the leaf's mesh to the door's own animation, degrees: the leaves hinged on the other side are turned round.</summary>
	[Property] public float InitialYawRotationOffset { get; set; }
	/// <summary>It does not open for somebody who has its hinge on their left.</summary>
	[Property] public bool DisableLeftHingedApproach { get; set; }
	/// <summary>It does not open for somebody who has its hinge on their right.</summary>
	[Property] public bool DisableRightHingedApproach { get; set; }
	/// <summary>Whether it works at all.</summary>
	[Property] public bool Works { get; set; } = true;
	/// <summary>What it is doing.</summary>
	[Property, ReadOnly] public States State { get; private set; }
	/// <summary>Door.OpenedState: from which side it was opened last, 0 with the hinge on the right, 1 on the left, 2 not yet.</summary>
	[Property, ReadOnly] public int OpenedState { get; private set; } = 2;

	/// <summary>What the game's doors can do; null until it is read (<see cref="Want"/>).</summary>
	internal static AntDoor Data { get; set; }
	static bool reading;

	CatalystMount mount;
	Transform shut;                                      // the leaf in the world as it hangs shut
	AntDoor.Move move; float from, turned, was; double began; int heard;
	bool near, asked; TimeUntil look;

	internal static void Hang( GameObject leaf, CatalystMount mount, DoorLogic said )
	{
		var door = leaf.AddComponent<PamAntDrivenMeshPartsEntity>( false );
		door.mount = mount;
		(door.InitialYawRotationOffset, door.DisableLeftHingedApproach, door.DisableRightHingedApproach, door.Works) = (said.InitialYawRotationOffset, said.DisableLeftHingedApproach, said.DisableRightHingedApproach, said.Enabled);
		door.Enabled = true;
	}

	protected override void OnStart() => shut = WorldTransform;

	/// <summary>The door's own space: at its hinge, facing where its animation does; the shut leaf lies along its right.</summary>
	public Transform Space => new( shut.Position, Rotation.FromYaw( shut.Rotation.Yaw() + InitialYawRotationOffset ) );
	/// <summary>Where its handle is, in the world, as the leaf stands now.</summary>
	public Vector3 Handle => Space.Position + Rotation.FromYaw( Space.Rotation.Yaw() + turned ) * Pivot;
	static Vector3 Pivot => Data is { } d ? new Vector3( d.Pivot.X, d.Pivot.Y, d.Pivot.Z ) * Metre : new Vector3( 0, -1.12f, 1.14f ) * Metre;
	/// <summary>The middle of the shut leaf at that height, metres: what must be in plain sight of whoever opens it (Query.InteractWithDoor's ray, 0.6 m along the leaf).</summary>
	public Vector3 Middle( float up ) => Space.PointToWorld( new Vector3( 0, -0.6f, up ) * Metre );

	/// <summary>Whether it can be opened by somebody standing there, by the side they are on (Query.FindDoor: in front of it its hinge is on their right, behind it on their left).</summary>
	public bool Opens( Vector3 at, out bool left )
	{
		left = Vector3.Dot( (at - shut.Position).WithZ( 0 ), Space.Rotation.Forward ) <= 0;
		return Works && Data is not null && State == States.IsClosed && !(left ? DisableLeftHingedApproach : DisableRightHingedApproach);
	}

	/// <summary>The move the game's DoorDatabase has for that side and that button (<see cref="AntDoor.Use"/> and the others); null: none.</summary>
	internal AntDoor.Move MoveFor( bool left, int button ) => Data?.Opens( left, button, 2 );   // Door.Type is left at TwoWay by everything read; the sides are written off by the two flags

	/// <summary>It does that, for everybody, from that tick of it.</summary>
	internal void Do( AntDoor.Move what, float tick = 0 ) { if ( what is not null ) Does( shut.Position, shut.Rotation, what.Name, tick ); }

	/// <summary>Tell it to shut, for everybody: the logic prefab's input of that name. In the city only missions send it.</summary>
	public void ForceClose() { if ( State == States.IsOpen ) Do( Data?.Shuts( OpenedState ) ); }

	static PamAntDrivenMeshPartsEntity At( Vector3 at, Rotation turned ) =>
		Game.ActiveScene?.GetAllComponents<PamAntDrivenMeshPartsEntity>().FirstOrDefault( d => d.shut.Position.Distance( at ) < 1 && d.shut.Rotation.Distance( turned ) < 2 );

	/// <summary>On every machine: the door that hangs there. Where that part of the city isn't loaded there is none; it asks when it is (<see cref="Asks"/>).</summary>
	[Rpc.Broadcast( NetFlags.Reliable )]
	static void Does( Vector3 at, Rotation turned, string what, float tick ) => At( at, turned )?.Begins( what, tick );
	/// <summary>Somebody has come near a door for the first time: those for whom it stands open say so.</summary>
	[Rpc.Broadcast( NetFlags.Reliable )]
	static void Asks( Vector3 at, Rotation turned )
	{
		if ( Rpc.Caller == Connection.Local || At( at, turned ) is not { State: States.OpenDoor or States.IsOpen, OpenedState: var opened } ) return;
		using ( Rpc.FilterInclude( Rpc.Caller ) ) Stands( at, turned, opened );
	}
	[Rpc.Broadcast( NetFlags.Reliable )]
	static void Stands( Vector3 at, Rotation turned, int opened ) { if ( At( at, turned ) is { State: States.IsClosed, move: null } door && opened is 0 or 1 ) { door.OpenedState = opened; door.State = States.IsOpen; door.Turn( opened == 1 ? 90 : -90 ); } }

	void Begins( string what, float tick )
	{
		if ( Data?.Moves.GetValueOrDefault( what ) is not { } next || (next.Pair is null) != (State == States.IsOpen) || State is States.OpenDoor or States.ForceCloseDoor ) return;
		(move, from, was, began, heard) = (next, tick, turned, Time.NowDouble, 0); State = next.Pair is null ? States.ForceCloseDoor : States.OpenDoor; if ( next.Opened >= 0 ) OpenedState = next.Opened;
		while ( heard < next.Sounds.Count && next.Sounds[heard].Tick < tick ) heard++;
		LayerMoves( true );
	}

	/// <summary>A move of it begins (a door that is opened or barged away from somebody, a door that shuts), or is over.</summary>
	partial void LayerMoves( bool begins );
	/// <summary>A step of the physics, its camera near.</summary>
	partial void LayerStep();

	/// <summary>The tick of its move it is at now.</summary>
	internal float Tick => move is null ? 0 : from + (float)(Time.NowDouble - began) * 60;

	protected override void OnUpdate()
	{
		if ( move is not { } m ) return;
		float tick = MathF.Min( Tick, m.Ends );
		// Door.Master goes into OpenDoor over 4 ticks (a BlendCurve)
		float leaf = m.LeafAt( tick ); Turn( was + (leaf - was) * Math.Clamp( (tick - from) / 4, 0, 1 ) );
		for ( ; heard < m.Sounds.Count && m.Sounds[heard].Tick <= tick; heard++ ) Sounds( m.Sounds[heard].Patch, m.Sounds[heard].Event );
		if ( tick < m.Ends ) return;
		State = State == States.ForceCloseDoor ? States.IsClosed : States.IsOpen; move = null; if ( State == States.IsClosed ) Turn( 0 );
		LayerMoves( false );
	}

	protected override void OnFixedUpdate()
	{
		if ( near ) LayerStep(); if ( !look ) return; look = 0.25f;
		if ( Scene.Camera is not { } camera ) return; float far = camera.WorldPosition.Distance( shut.Position ) / Metre;
		// the culling of its logic: 30 m. What doors can do is read before anybody can reach it
		near = far < 30; if ( !near ) { look = 1; return; }
		if ( !asked && Networking.IsActive ) { asked = true; Asks( shut.Position, shut.Rotation ); }
		Want( mount );
	}

	/// <summary>Read what doors can do, once; Faith's own data reads it with the rest (FaithPoses.Load).</summary>
	static void Want( CatalystMount mount )
	{
		if ( Data is not null || reading || mount?.Frostbite is not { } fs ) return; reading = true;
		_ = GameTask.RunInThreadAsync( () =>
		{
			try
			{
				var package = new AntPackage( fs.Read( fs.Res["animations/antanimations/levels/sp/sp_maincity/sp_maincity_win32_antstate"] ) );
				Read( mount, package, ( name, rig ) => AntClip.Read( package, name, rig ) );
			}
			catch ( Exception e ) { Log.Warning( $"Catalyst: doors not read: {e}" ); }
			finally { reading = false; }
		} );
	}
	internal static AntDoor Read( CatalystMount mount, AntPackage package, Func<string, string, AntClip> clips ) =>
		Data = AntDoor.Read( mount.Frostbite, package, clips, mount.Skeletons.All.FirstOrDefault( s => s.Name.EndsWith( "/" + AntDoor.SkeletonName, StringComparison.OrdinalIgnoreCase ) ) ) ?? Data;

	/// <summary>The leaf that far round from where it hangs shut.</summary>
	void Turn( float leaf ) { turned = leaf; WorldRotation = Rotation.FromAxis( Vector3.Up, leaf ) * shut.Rotation; }

	/// <summary>
	/// The sound characters/faithcharacter plays for the hand or the foot on it (its PamMovementImpactSound's DoorOpen, DoorBarge and DoorKick),
	/// for everybody near and whoever did it, with what the leaf is made of.
	/// </summary>
	void Sounds( string patch, uint what )
	{
		var at = Handle; var ahead = WorldRotation.Forward * 0.3f * Metre; var tr = Scene.Trace.Ray( at + ahead, at - ahead ).WithoutTags( "trigger", "npc", "player" ).Run();
		Scene.GetSystem<FrostbiteOneShots>()?.Play( mount, patch, what, () => IsValid ? Handle : null, given: tr.Hit ? [(ImpactMaterial, (float)SurfaceLoader.Number( tr.Surface ))] : null );
	}
	const uint ImpactMaterial = unchecked( (uint)-714739424 );
}
