using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith's neck bending down with her look (the "swan neck"), from the game's data and code (traced 2026-12-20; FAITH_MAP 2j):
// - FaithMainLayer (LodLayersControllerAsset {bc300800}) has a fourth layer: ClipController StandSwanNeck (Modes 5 = an additive pose clip),
//   BlendMode 1 (additive), no mask, weight signal Character.Swanneck. Its clip bends Neck, Neck1 and Head forward and moves CameraJoint
//   19.5 cm ahead and 2.7 cm down, so looking down the view leaves the body's open neck behind it.
// - The post-query kernel (a0350800): Character.Swanneck := (-Character.LookPitch / 1.6) * Character.Weight.SwanNeck.
// - The layer controller (0x142ea0700) adds a layer only when its weight is above 1.52588e-5: looking up (a negative weight) adds nothing.
// - Character.Weight.SwanNeck (default 0) is set by FloatGameStateTags (Mode 1, set) on state-flow nodes: 1 on Locomotion, Jump, Fall,
//   JumpFromSplineOrHang, HeavyLanding, LandConduit, Springboard, the balance, bar, monkey, ladder and pipe nodes and others; 0 on Fwd and
//   FwdRunStart (running ahead), IntoHang, Hangidle, the ladder / pipe idles and climbs. All of them ResetOnLeave 2. StandToCrouchSeq takes it
//   from 1 to 0 over ticks 0..20 (ResetOnLeave 1), CrouchToStandSeq from 0 to 1 over ticks 5..16 (ResetOnLeave 0).
// - A tag (0x142b5f850 / 0x142b60090 / 0x142b5fb30): on begin it saves the state's value; every update it writes Value x its curve; on leave
//   ResetOnLeave 1 writes the default, 2 the saved value, 0 its own value at the end. So the state carries over between states.
// Ours, said plainly (GAPS.md):
// - the mount's states stand for the game's nodes: Stand and the locomotion nodes = Locomotion, its forward node = Fwd, the air = Jump /
//   Fall / JumpFromSplineOrHang, the hard landing = HeavyLanding, the hang = IntoHang / Hangidle; nodes the mount passes straight through
//   (conduits, FwdRunStart, CrouchFwdRunStart) are left out; the crouch's StandToCrouch / CrouchToStand nodes are not played, so their
//   sequences' tags run on the mount's crouch entry (standing still) and exit (standing still) by their own ticks.
// - updates: children before parents, from the code: a state-flow node (0x142ea1950) evaluates its child controller first (vtable +0x48),
//   then its own tag collections (0x142c3da70 -> 0x142c3d980, each collection's +0x28). So Locomotion's 1 is written after Fwd's 0 every
//   frame: the neck bends while running ahead too (the user saw it, 2026-12-20; the child's 0 only shows when its parent writes nothing).
// - a node that blends out stays active until its blend is done, then leaves (children before parents); of two nodes in a transition the
//   outgoing one updates first - that order within one transition is not read.
// - the frame of StandSwanNeck shown: its last (frame 0 is the identity; a 1-tick clip controller held at its end - not traced).
// - the additive combine (read 2026-12-21, CatalystFaith.Additive.cs): position + w delta, rotation base * nlerp(I, delta, w).
public sealed partial class CatalystFaithMode
{
	/// <summary>Character.Weight.SwanNeck now (its default 0).</summary>
	float swanWeight;
	/// <summary>The tags now active, in the order they began: their state's value when they began, and their ResetOnLeave.</summary>
	readonly List<(string Key, float Saved, int Leave)> swanActive = new();
	/// <summary>This frame's tags of what is shown, and those of what it is blending away from (kept by Change()).</summary>
	List<(string Key, float Value, int Leave)> swanNow = new(), swanOut;
	Shows swanShowsBefore = Shows.Stand; float stoopTick = -1, riseTick = -1;
	/// <summary>Character.Swanneck: the StandSwanNeck layer's weight this frame (0 when not added).</summary>
	float swanShown;

	void SwanReset() { swanWeight = 0; swanActive.Clear(); swanNow = new(); swanOut = null; stoopTick = riseTick = -1; swanShowsBefore = Shows.Stand; swanShown = 0; }

	/// <summary>The game nodes with a Character.Weight.SwanNeck tag that what is shown stands for (outer first).</summary>
	List<(string Key, float Value, int Leave)> SwanNodes()
	{
		var l = new List<(string, float, int)>();
		switch ( shows )
		{
			case Shows.Stand:
				if ( riseTick < 0 ) l.Add( ("Locomotion", 1, 2) ); // while CrouchToStand plays, its node stands instead
				break;
			case Shows.Loco:
				l.Add( ("Locomotion", 1, 2) );
				if ( node == 0 ) l.Add( ("Fwd", 0, 2) ); // Fwd Node plays FaithRunLayer (the forward blend space)
				break;
			case Shows.Clip: l.Add( ("Jump", 1, 2) ); break; // the take-off clip a jump without a jump sequence plays
			case Shows.Air:
				if ( JumpsOff( airSeq ) ) l.Add( ("JumpFromSplineOrHang", 1, 2) );
				else l.Add( falls ? ("Fall", 1, 2) : ("Jump", 1, 2) );
				break;
			// a bar: the Bar Stateflow Node's own weight, then its inner node's where it has one
			case Shows.Bar:
				foreach ( var n in new[] { FaithPoses.BarNode, bar?.Name } ) if ( FaithPoses.GameNode( n ) is { } tags ) foreach ( var f in tags.Floats ) if ( f.State == "Character.Weight.SwanNeck" ) l.Add( (n, f.Value, tags.FloatLeaves.GetValueOrDefault( f.State )) );
				break;
			case Shows.Sequence: if ( seqHeavy ) l.Add( ("HeavyLanding", 1, 2) ); break;
			case Shows.Hang:
				if ( hang == Hangs.Into ) l.Add( ("IntoHang", 0, 2) );
				else if ( hang == Hangs.Idle ) l.Add( ("Hangidle", 0, 2) );
				break;
		}
		// the crouch's sequences (their own tags, children of their nodes)
		if ( stoopTick >= 0 && SwanSequenceTag( "StandToCrouchSeq", stoopTick ) is { } stoop ) l.Add( stoop );
		if ( riseTick >= 0 && SwanSequenceTag( "CrouchToStandSeq", riseTick ) is { } rise ) l.Add( rise );
		return l;
	}

	/// <summary>A sequence's Character.Weight.SwanNeck tag at a tick, while its window runs.</summary>
	static (string, float, int)? SwanSequenceTag( string sequence, float tick )
	{
		if ( FaithPoses.Sequence( sequence ) is not { } q || q.FloatAt( "Character.Weight.SwanNeck", tick ) is not { } v ) return null;
		return (sequence, v, q.FloatLeaves.GetValueOrDefault( "Character.Weight.SwanNeck", 2 ));
	}

	/// <summary>When the sequence's tag window is over (its last tick), or -1 without one.</summary>
	static float SwanSequenceEnd( string sequence )
	{
		if ( FaithPoses.Sequence( sequence ) is not { } q ) return -1; float end = -1;
		foreach ( var f in q.Floats ) if ( f.State == "Character.Weight.SwanNeck" ) end = MathF.Max( end, f.To );
		return end;
	}

	/// <summary>Called by Change(): what was shown keeps its tags until its blend is done.</summary>
	void SwanChange() => swanOut = swanNow;

	/// <summary>
	/// The tags' work for this frame (begin, leave, update) and the layer's weight: Character.Swanneck = (-LookPitch / 1.6) * Weight.SwanNeck,
	/// added only above 1.52588e-5.
	/// </summary>
	void SwanStep( float dt, bool moving )
	{
		// the crouch's ways in and out, standing still (moving, CrouchConduit goes to CrouchWalk and CrouchWalk to CrouchFwdRunStart: no sequence)
		if ( shows == Shows.Crouch && swanShowsBefore is not (Shows.Crouch or Shows.Slide) && !moving ) { stoopTick = 0; riseTick = -1; }
		if ( swanShowsBefore == Shows.Crouch && shows == Shows.Stand && !moving ) { riseTick = 0; stoopTick = -1; }
		if ( shows != Shows.Crouch ) stoopTick = -1;           // StandToCrouch left early
		if ( shows != Shows.Stand ) riseTick = -1;             // CrouchToStand left (MoveOut, a fall)
		if ( stoopTick >= 0 ) { stoopTick += dt * 60; if ( stoopTick > SwanSequenceEnd( "StandToCrouchSeq" ) ) stoopTick = -1; }
		if ( riseTick >= 0 ) { riseTick += dt * 60; if ( riseTick > SwanSequenceEnd( "CrouchToStandSeq" ) ) riseTick = -1; }
		swanShowsBefore = shows;

		swanNow = SwanNodes();
		if ( fade >= 1 ) swanOut = null;
		// in update order: each state's nodes deepest first (a node's tags after its children's); a parent both states share updates after
		// the children of both (its last place kept)
		var order = new List<(string Key, float Value, int Leave)>();
		if ( swanOut is not null ) for ( int i = swanOut.Count - 1; i >= 0; i-- ) order.Add( swanOut[i] );
		for ( int i = swanNow.Count - 1; i >= 0; i-- ) order.Add( swanNow[i] );
		var live = new List<(string Key, float Value, int Leave)>();
		for ( int i = 0; i < order.Count; i++ ) if ( !order.Skip( i + 1 ).Any( x => x.Key == order[i].Key ) ) live.Add( order[i] );
		// begin: save the state's value
		foreach ( var t in live ) if ( !swanActive.Exists( a => a.Key == t.Key ) ) swanActive.Add( (t.Key, swanWeight, t.Leave) );
		// leave, children before parents: 1 = the default (0), 2 = the saved value, 0 = keep the last written
		for ( int i = swanActive.Count - 1; i >= 0; i-- )
		{
			var a = swanActive[i]; if ( live.Exists( t => t.Key == a.Key ) ) continue;
			if ( a.Leave == 1 ) swanWeight = 0; else if ( a.Leave == 2 ) swanWeight = a.Saved;
			swanActive.RemoveAt( i );
		}
		// update: Mode 1, the value times its curve
		foreach ( var t in live ) swanWeight = t.Value;

		float w = float.IsNaN( lookPitch ) ? 0 : -lookPitch / 1.6f * swanWeight;
		swanShown = w > 1.52588e-5f ? w : 0;
	}

	/// <summary>A bone's local pose with StandSwanNeck laid on at this frame's weight.</summary>
	Transform SwanLaid( int bone, Transform local )
	{
		if ( swanShown <= 0 || FaithPoses.SwanNeck is not { } d || bone >= d.Length || d[bone] is not { } delta ) return local;
		return new Transform( local.Position + delta.Position * swanShown, local.Rotation * FaithAdditive.Weighted( delta.Rotation, swanShown ) );
	}
}
