using System;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The s&box layer: her feet on the rungs of ladders that are not Catalyst's. In LadderClimbUp and LadderClimbUpFast each foot stands still in the world
// while she rises, and comes down 1.28 m higher: a rung a foot on Catalyst's own ladders, whose rungs are 0.64 m apart. The game moves nothing for the
// rungs (no hand or foot IK on ladders), it does not have to. Elsewhere they are closer or further apart, Half-Life's 16 units where hers are 24. So,
// ours: a foot that stands on such a ladder stands on the rung nearest to where the clip has it, at most half a step up or down; it is brought there
// over six ticks (the game's own foot placement takes as many), and keeps the difference on its way to the next one. Only the legs bend for it, for
// both of her bodies; her way and her pace stay as they are. (Her hands on the rails: FaithLayer.LadderHands.cs.)
public sealed partial class CatalystFaithMode
{
	sealed class RungFoot { public float From, To, Now, Counter = 6, Was = float.NaN, Speed; public int Rung = int.MinValue; public bool Stands; }
	readonly RungFoot[] rungFeet = { new(), new() }; int[] legBone; string rungNote = "-";
	static readonly string[] LegBones = { "LeftUpLeg", "LeftLeg", "LeftFoot", "LeftToeBase", "RightUpLeg", "RightLeg", "RightFoot", "RightToeBase",
		"LeftArm", "LeftForeArm", "LeftHand", "LeftHandMiddle1", "RightArm", "RightForeArm", "RightHand", "RightHandMiddle1" };

	partial void LayerFeet( float dt )
	{
		bool feet = RungFeet( dt ), hands = RailHands( dt ); if ( !feet && !hands ) return; var parents = FaithPoses.Parents;
		for ( int b = 0; b < model.Length; b++ ) { int p = parents[b]; model[b] = p >= 0 && p < b ? model[p].ToWorld( locals[b] ) : locals[b]; }
		if ( modelFeet is not null && modelFeet.Length == model.Length ) Array.Copy( model, modelFeet, model.Length );
	}
	bool LimbBones( float dt )
	{
		if ( FaithPoses.Bones is not { } names || FaithPoses.Parents is null || model is null || locals is null || dt <= 0 ) return false;
		legBone ??= Array.ConvertAll( LegBones, n => Array.IndexOf( names, n ) ); return Array.IndexOf( legBone, -1 ) < 0;
	}

	bool RungFeet( float dt )
	{
		bool on = onLadder is not null && ReferenceEquals( onLadder.Line, railLine ) && onLadder.Rungs.Step > 4 && rail is Rails.Start or Rails.Up or Rails.Down or Rails.Idle;
		if ( !on && rungFeet[0].Now == 0 && rungFeet[1].Now == 0 ) { rungNote = "-"; rungFeet[0].Was = rungFeet[1].Was = float.NaN; return false; }
		if ( !LimbBones( dt ) ) return false;
		var root = Animated.WorldTransform; float ticks = dt * 60; bool any = false; rungNote = "";
		for ( int side = 0; side < 2; side++ )
		{
			var f = rungFeet[side]; float want = 0;
			if ( on )
			{
				var up = railLine.Tangent; var toe = root.PointToWorld( model[legBone[side * 4 + 3]].Position ); float sole = Vector3.Dot( toe - onLadder.Rungs.One, up ) - ToeEffectorOffset * Metre, step = onLadder.Rungs.Step;
				float off = MathF.Abs( Vector3.Dot( toe - railLine.A, railLine.Normal ) ) / Metre;   // on its way the foot is behind her
				float speed = float.IsNaN( f.Was ) ? 0 : (sole - f.Was) / dt / Metre; f.Speed += (speed - f.Speed) * Math.Clamp( dt / 0.025f, 0, 1 ); f.Was = sole;
				f.Stands = off < 0.09f && MathF.Abs( f.Speed ) < (f.Stands ? 0.7f : 0.45f);   // metres a second; on its way it does two and more
				if ( f.Stands )
				{
					if ( f.Rung == int.MinValue || MathF.Abs( f.Rung * step - sole ) > 0.6f * step ) f.Rung = (int)MathF.Round( sole / step );
					// on the floor at the ladder's foot it is on no rung
					float floor = Vector3.Dot( railLine.A - onLadder.Rungs.One, up ); want = sole < floor + 0.12f * Metre || f.Rung * step < floor ? 0 : f.Rung * step - sole;
				}
				else { f.Rung = int.MinValue; want = f.To; }
				if ( rail == Rails.Idle && !f.Stands ) want = 0;   // sliding down
			}
			else { f.Was = float.NaN; f.Rung = int.MinValue; f.Stands = false; }
			if ( MathF.Abs( want - f.To ) > 1 ) { f.From = f.Now; f.Counter = 0; }
			f.To = want; f.Counter = MathF.Min( 6, f.Counter + ticks ); f.Now = f.From + (f.To - f.From) * f.Counter / 6; if ( MathF.Abs( f.Now ) < 0.01f ) f.Now = 0;
			rungNote += (side == 0 ? "L" : " R") + (f.Stands ? "+" : "-") + $"{f.Now:0.0}"; if ( f.Now != 0 && Leg( side * 4, root.Rotation.Inverse * (railLine?.Tangent ?? Vector3.Up) * f.Now ) ) any = true;
		}
		return any;
	}

	/// <summary>One leg (or arm: shoulder, elbow, hand) bent so that its foot is `by` from where the pose has it (her model's space), the foot turned as before and the knee to the same side.</summary>
	bool Leg( int at, Vector3 by )
	{
		var (hip, knee, foot) = (model[legBone[at]], model[legBone[at + 1]], model[legBone[at + 2]]); var goal = foot.Position + by;
		float upper = (knee.Position - hip.Position).Length, lower = (foot.Position - knee.Position).Length; if ( upper < 0.1f || lower < 0.1f ) return false;
		var way = goal - hip.Position; float far = Math.Clamp( way.Length, MathF.Abs( upper - lower ) + 0.01f, (upper + lower) * 0.999f ); way = way.Normal; goal = hip.Position + way * far;
		var bend = knee.Position - hip.Position; bend -= way * Vector3.Dot( bend, way ); if ( bend.Length < 1e-3f ) return false;
		float along = (upper * upper + far * far - lower * lower) / (2 * far); var bent = hip.Position + way * along + bend.Normal * MathF.Sqrt( MathF.Max( 0, upper * upper - along * along ) );
		var hipTurn = Rotation.FromToRotation( (knee.Position - hip.Position).Normal, (bent - hip.Position).Normal ) * hip.Rotation;
		var kneeTurn = Rotation.FromToRotation( hipTurn * (hip.Rotation.Inverse * (foot.Position - knee.Position)).Normal, (goal - bent).Normal ) * (hipTurn * (hip.Rotation.Inverse * knee.Rotation));
		var parents = FaithPoses.Parents; int h = legBone[at], k = legBone[at + 1], f = legBone[at + 2];
		// in the bones' own chains: a roll bone between them keeps its place
		Transform Above( int b, Transform[] m ) => parents[b] is >= 0 and var p ? m[p] : global::Transform.Zero;
		locals[h] = locals[h].WithRotation( Above( h, model ).Rotation.Inverse * hipTurn );
		if ( parents[k] == h && parents[f] == k ) { locals[k] = locals[k].WithRotation( hipTurn.Inverse * kneeTurn ); locals[f] = locals[f].WithRotation( kneeTurn.Inverse * foot.Rotation ); return true; }
		return false;
	}
}
