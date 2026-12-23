using System;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// Puts the feet on the floor that is there. The animations were all taken on a flat one; on stairs, a slope or a kerb each foot goes as
/// much up or down as the floor does under it, the hips go along with the lower one, and the knees make up for the rest. How much of a
/// foot there is comes from the game's own settings for this (PamFootPlant: 4 centimetres of toe, 12 of foot); the way it is done is ours.
/// </summary>
sealed class FrostbiteFeet
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	/// <summary>Metres: how far up or down a foot looks for the floor, and how far in front of the ankle its ball is.</summary>
	public const float Reaches = 0.45f; const float Ball = 0.14f, Toes = 0.2f, Heel = 0.12f;
	/// <summary>How far a foot tips with the floor, and how high it may be lifted (both ankles, in metres) to still count as standing on it.</summary>
	const float Tips = 35, Stands = 0.14f, Lifted = 0.3f;

	sealed class Foot { public string Side; public float? Floor; public Vector3 Normal = Vector3.Up, Back; public float Off;
		/// <summary>The floor it has chosen, as seen from where the body stands, and for where that was.</summary>
		public float Chosen; public Vector3 Facing, For, Stood; public bool Has; }
	readonly Foot[] feet = { new() { Side = "Left" }, new() { Side = "Right" } }; float sunk, share;

	/// <summary>
	/// Changes a pose, given in the world by the names of the bones, to the floor. <paramref name="under"/> finds the floor below a point: its
	/// height and which way it faces; <paramref name="blocks"/> how far one gets between two points, null if all the way. Off while it falls.
	/// </summary>
	public void Plant( Dictionary<string, Transform> pose, Vector3 origin, float speed, Func<Vector3, (float Height, Vector3 Normal)?> under, Func<Vector3, Vector3, float?> blocks, bool on, float dt )
	{
		share = Math.Clamp( share + (on ? dt : -dt) / 0.15f, 0, 1 ); if ( share <= 0 || dt <= 0 ) { foreach ( var f in feet ) (f.Floor, f.Has) = (null, false); return; }
		float quick = MathF.Max( 4, speed / Metre * 1.5f ) * Metre * dt;
		foreach ( var f in feet )
		{
			if ( !pose.TryGetValue( f.Side + "Foot", out var ankle ) || !pose.TryGetValue( f.Side + "Leg", out var knee ) ) return;
			// the toes point to where the shin does not: away from it and level
			var ahead = pose.TryGetValue( f.Side + "ToeBase", out var toe ) ? (toe.Position - ankle.Position).WithZ( 0 ).Normal : default; var (floor, normal) = (origin.z, Vector3.Up);
			if ( under( ankle.Position.WithZ( origin.z ) ) is { } heel )
			{
				(floor, normal) = heel;
				// its ball on the next step: it stands as high as the higher of the two, and not through it
				if ( !ahead.IsNearZeroLength && under( (ankle.Position + ahead * Ball * Metre).WithZ( origin.z ) ) is { } front ) { float slope = heel.Height - Vector3.Dot( heel.Normal, ahead ) / MathF.Max( heel.Normal.z, 0.3f ) * Ball * Metre; if ( front.Height > slope + 0.03f * Metre ) (floor, normal) = (front.Height, Vector3.Up); }
			}
			// Somebody who stands still sways a little, and at the edge of a step the foot would go up and down with it: it stays where it is until it has really moved.
			if ( f.Has && (origin - f.Stood).WithZ( 0 ).Length < 0.02f * Metre && (ankle.Position - f.For).WithZ( 0 ).Length < 0.09f * Metre ) { var by = (ankle.Position - f.For).WithZ( 0 ); (floor, normal) = (origin.z + f.Chosen - Vector3.Dot( f.Facing, by ) / MathF.Max( f.Facing.z, 0.3f ), f.Facing); }
			else (f.Has, f.Chosen, f.Facing, f.For, f.Stood) = (true, floor - origin.z, normal, ankle.Position, origin);
			f.Floor = f.Floor is { } was && MathF.Abs( was - floor ) < 2 * Metre ? was + Math.Clamp( floor - was, -quick, quick ) : floor;
			// before a step that is too high for it the foot stands back, or it would be in it
			float lifted = (ankle.Position.z - origin.z) / Metre; var back = Vector3.Zero;
			if ( !ahead.IsNearZeroLength && lifted < Lifted ) { var low1 = ankle.Position.WithZ( f.Floor.Value + 0.06f * Metre ); if ( blocks( low1 - ahead * Heel * Metre, low1 + ahead * Toes * Metre ) is { } free ) back = -ahead * Math.Clamp( (Heel + Toes) * Metre - free, 0, (Heel + Toes) * Metre ) * Math.Clamp( (Lifted - lifted) / (Lifted - Stands), 0, 1 ); }
			f.Back = Vector3.Lerp( f.Back, back * share, Math.Clamp( 18 * dt, 0, 1 ) );
			f.Normal = Vector3.Lerp( f.Normal, normal, Math.Clamp( 15 * dt, 0, 1 ) ).Normal; f.Off = Math.Clamp( f.Floor.Value - origin.z, -Reaches * Metre, Reaches * Metre ) * share;
		}

		float low = Math.Clamp( MathF.Min( feet[0].Off, feet[1].Off ), -Reaches * Metre, 0.2f * Metre ); sunk += (low - sunk) * Math.Clamp( 12 * dt, 0, 1 );
		if ( MathF.Abs( sunk ) < 0.05f && feet.All( f => MathF.Abs( f.Off ) < 0.05f && f.Back.Length < 0.05f && f.Normal.z > 0.9999f ) ) return;
		var down = Vector3.Up * sunk; var was1 = feet.Select( f => (Hip: pose[f.Side + "UpLeg"], Knee: pose[f.Side + "Leg"], Ankle: pose[f.Side + "Foot"], Toe: pose.TryGetValue( f.Side + "ToeBase", out var t ) ? t : (Transform?)null) ).ToArray();
		foreach ( var name in pose.Keys.ToArray() ) pose[name] = pose[name] with { Position = pose[name].Position + down };
		for ( int i = 0; i < 2; i++ )
		{
			var f = feet[i]; var (hip, knee, ankle, toe) = was1[i]; float height = (ankle.Position.z - origin.z) / Metre, stood = Math.Clamp( (Lifted - height) / (Lifted - Stands), 0, 1 ) * share;
			var tip = Rotation.Slerp( Rotation.Identity, Rotation.FromToRotation( Vector3.Up, Upright( f.Normal ) ), stood );
			Vector3 a = hip.Position + down, c = ankle.Position + Vector3.Up * f.Off + f.Back; float upper = (knee.Position - hip.Position).Length, lower = (ankle.Position - knee.Position).Length;
			var to = c - a; float far = Math.Clamp( to.Length, MathF.Abs( upper - lower ) + 0.1f, (upper + lower) * 0.998f ); var axis = to.Normal; c = a + axis * far;
			// the knee stays on the side it was on
			var line = (ankle.Position - hip.Position).Normal; var bend = (knee.Position - hip.Position).SubtractDirection( line ); var front = toe is { } t ? (t.Position - ankle.Position).WithZ( 0 ).Normal : default; bend = (bend + front * 0.02f * Metre).SubtractDirection( axis ).Normal;
			float along = (upper * upper - lower * lower + far * far) / (2 * far), aside = MathF.Sqrt( MathF.Max( upper * upper - along * along, 0 ) ); var b = a + axis * along + bend * aside;
			pose[f.Side + "UpLeg"] = new( a, Rotation.FromToRotation( knee.Position - hip.Position, b - a ) * hip.Rotation ); pose[f.Side + "Leg"] = new( b, Rotation.FromToRotation( ankle.Position - knee.Position, c - b ) * knee.Rotation );
			pose[f.Side + "Foot"] = new( c, tip * ankle.Rotation ); if ( toe is { } t2 ) pose[f.Side + "ToeBase"] = new( c + tip * (t2.Position - ankle.Position), tip * t2.Rotation );
		}
	}

	static Vector3 Upright( Vector3 normal ) { float lean = Vector3.GetAngle( Vector3.Up, normal ); return lean <= Tips ? normal : Vector3.Slerp( Vector3.Up, normal, Tips / lean ).Normal; }
}
