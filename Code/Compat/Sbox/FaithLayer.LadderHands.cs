using System;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The s&box layer: her hands on the side rails of ladders that are not Catalyst's. The climbing clips hold the rails of Catalyst's own ladders
// (climbladder_384 / _768, constructionladder_h384_lower: plates from 11.3 to 12 units to each side; her knuckles are 13 out), and the game moves no hand while she climbs
// (its hand IK is on only while she changes hands looking about). So, ours: a hand that holds is as far off this ladder's rail as the clip has it off
// Catalyst's, on the same side of it, and the arm bends for it. It is brought there over six ticks and keeps the difference on its way up; over the top, until it lets go. Rails further
// from hers than 0.17 m (wide nets, two ladders side by side) are left alone, and so are ladders nobody tells the rails of.
public sealed partial class CatalystFaithMode
{
	const float RailInner = 0.3f, RailOuter = 0.32f, RailMost = 0.17f;   // metres
	readonly RungFoot[] railHands = { new(), new() }; string railHandNote = "-"; Vector3 railAcross;   // the way across the ladder she is or was on

	bool RailHands( float dt )
	{
		bool on = onLadder is { Rungs.Rails.Length: > 0 } && ReferenceEquals( onLadder.Line, railLine ) && rail is Rails.Start or Rails.Up or Rails.Down or Rails.Idle or Rails.ExitTop;
		if ( !on && railHands[0].Now == 0 && railHands[1].Now == 0 ) { railHandNote = "-"; railHands[0].Was = railHands[1].Was = float.NaN; railHands[0].To = railHands[1].To = 0; return false; }
		if ( !LimbBones( dt ) ) return false;
		var root = Animated.WorldTransform; bool any = false; railHandNote = "";
		for ( int side = 0; side < 2; side++ )
		{
			var f = railHands[side]; float want = 0;
			if ( on )
			{
				var across = railAcross = Vector3.Cross( railLine.Tangent, railLine.Normal ).Normal; var knuckles = root.PointToWorld( model[legBone[8 + side * 4 + 3]].Position ) - railLine.A;
				float high = Vector3.Dot( knuckles, railLine.Tangent ), off = Vector3.Dot( knuckles, railLine.Normal ) / Metre, out0 = Vector3.Dot( knuckles, across ), far = MathF.Abs( out0 ) / Metre;
				float speed = float.IsNaN( f.Was ) ? 0 : (high - f.Was) / dt / Metre; f.Speed += (speed - f.Speed) * Math.Clamp( dt / 0.025f, 0, 1 ); f.Was = high;
				f.Stands = off is > -0.12f and < 0.03f && far is > 0.24f and < 0.44f && MathF.Abs( f.Speed ) < (f.Stands ? 0.7f : 0.45f);
				if ( f.Stands ) want = RailOff( out0, far, across ); else if ( rail is not (Rails.Idle or Rails.ExitTop) ) want = f.To;
			}
			else { f.Was = float.NaN; f.Stands = false; }
			if ( MathF.Abs( want - f.To ) > 1 ) { f.From = f.Now; f.Counter = 0; }
			f.To = want; f.Counter = MathF.Min( 6, f.Counter + dt * 60 ); f.Now = f.From + (f.To - f.From) * f.Counter / 6; if ( MathF.Abs( f.Now ) < 0.01f ) f.Now = 0;
			railHandNote += (side == 0 ? "L" : " R") + (f.Stands ? "+" : "-") + $"{f.Now:0.0}"; if ( f.Now != 0 && Leg( 8 + side * 4, root.Rotation.Inverse * railAcross * f.Now ) ) any = true;
		}
		return any;
	}

	/// <summary>How far (units along `across`) a hand `at` units from the line has to go to be at this ladder's rail as it is at Catalyst's.</summary>
	float RailOff( float at, float far, Vector3 across )
	{
		float hers = MathF.Sign( at ), best = 0, least = RailMost * Metre;
		foreach ( var (point, half) in onLadder.Rungs.Rails )
		{
			float middle = Vector3.Dot( point - railLine.A, across ) * hers; if ( middle <= 0 ) continue;
			float to = far > (RailInner + RailOuter) / 2 ? middle + half + (far - RailOuter) * Metre : middle - half - (RailInner - far) * Metre, by = to - far * Metre;
			if ( MathF.Abs( by ) < least ) { least = MathF.Abs( by ); best = by * hers; }
		}
		return best;
	}
}
