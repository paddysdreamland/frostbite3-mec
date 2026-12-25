using System;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The s&box layer: jumps of one step on ladders and pipes, shown as a short way. The game's drivers put her on the line at once: the climb's
// (FollowSpline) when the start is left with W held long before the start's own (IntoSpline) has brought her there - half a metre onto a pipe grabbed out of
// a wall-run - and again where the climb or an exit wants her elsewhere than the start or the climb had her. Nothing was found in the game's code or
// data that softens it (read 2026-12-25: 0x142f0cb60, 0x142f3db00, 0x142ce2440, 0x142cdcc50; the driver added last wins, with no weight), and it does not
// look like that in the game (user). So this is ours: where she IS stays the game's, only where her body and her eyes are SHOWN goes there over the
// time her pose takes to blend.
public sealed partial class CatalystFaithMode
{
	/// <summary>
	/// A step this much longer (metres) than the one before it is a jump. One step, once: the step after it is only the new measure, eased or not. (Measured
	/// against the step before the jump, as it was at first, every step of a fast slide or of the top exit counted as a jump again and added up: she was shown
	/// 3.6 m past a pipe's top and pulled back, and under a pipe's foot. User 2026-12-25.) Slowing down and stopping is no jump: a slide stops at once.
	/// </summary>
	const float JumpOfAStep = 0.08f;
	Vector3 easeFull, easeNow, easeWas, stepWas; float easeAge, easeLasts, stepAt = -1; bool stepJumped;

	partial void LayerPlaced( Vector3 from, Vector3 to )
	{
		var step = to - from; bool goesOn = Time.Now - stepAt < 0.1f && Time.Now > stepAt; stepAt = Time.Now;
		if ( goesOn && !stepJumped && step.Length > stepWas.Length + JumpOfAStep * Metre )
		{
			easeFull = easeNow + stepWas - step; easeAge = 0; easeLasts = Math.Clamp( fadeLength, 10 * Tick, 0.5f );
			shownYawFrom = lastShownYaw; stepJumped = true; return;
		}
		stepWas = step; stepJumped = false;
	}

	/// <summary>After every step: how far from her place she is still shown.</summary>
	void Eased( float dt )
	{
		easeWas = easeNow; if ( easeFull == Vector3.Zero ) return; easeAge += dt;
		float k = Math.Clamp( easeAge / easeLasts, 0, 1 ); easeNow = easeFull * (1 - k * k * (3 - 2 * k)); if ( k >= 1 ) easeFull = easeNow = Vector3.Zero;
	}

	partial void LayerShown( float part, ref Vector3 place ) => place += Vector3.Lerp( easeWas, easeNow, part );
}
