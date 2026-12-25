using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Base;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Metres = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The rope along a line (PamGameSplineRenderEntityData, traced 2026-12-25; C:/FrostbitePort/reference/faith_map/splines/SPLINE_MAP.md 14): the cable
/// of a zip line. The game lays a skinned rope of 201 rings along the line when it comes to be (0x143921b70, 0x1439b3350) and leaves it so, therefore
/// it is made once here, as a mesh without bones. (A zip line that is FIRED grows out with a whip, 0x143926830: that comes with the missions.)
/// </summary>
public sealed class PamGameSplineRenderEntity : Component
{
	/// <summary>The line it hangs along; empty: the one on this GameObject.</summary>
	[Property] public PamGameSplineEntity Spline { get; set; }
	/// <summary>How much of the line stays bare at its start and its end, metres.</summary>
	[Property] public float StartOffset { get; set; }
	[Property] public float EndOffset { get; set; }
	/// <summary>The rope's size across.</summary>
	[Property] public float Scale { get; set; } = 1;
	/// <summary>The skinned mesh in the game's files.</summary>
	[Property] public string Model { get; set; } = "objects/rope/zipline_skinned_mesh";

	/// <summary>The skeleton the mesh is on: six bones of its own, then a joint for each ring.</summary>
	[Property] public string Skeleton { get; set; } = "animations/skeletons/magrope_ske";
	const int FirstJoint = 6;
	/// <summary>The rope shaders multiply the texture's way along the rope by "Scaleing", which the game's code sets rope by rope; here the mesh itself has that, so all share one material.</summary>
	internal static readonly IReadOnlyDictionary<string, Vector4> CodeValues = new Dictionary<string, Vector4> { ["Scaleing"] = Vector4.One };

	internal CatalystMount Mount; static int made; ModelRenderer drawn;

	protected override void OnEnabled() => Lay();
	protected override void OnDisabled() { if ( drawn.IsValid() ) drawn.GameObject.Destroy(); drawn = null; }

	/// <summary>Lays the rope along its line anew (it does not follow by itself when the line's points change).</summary>
	public void Lay()
	{
		OnDisabled(); var line = Spline.IsValid() ? Spline : GetComponent<PamGameSplineEntity>(); if ( !line.IsValid() || line.Line is not { } l ) return;
		if ( (Mount ?? GameMount.Mounted as CatalystMount) is not { Frostbite: { } fs } mount || !fs.Res.ContainsKey( Model ) || mount.Skeletons.All.FirstOrDefault( s => s.Name.Equals( Skeleton, StringComparison.OrdinalIgnoreCase ) ) is not { } rope || rope.Bones.Length < FirstJoint + 2 ) return;
		if ( (l.Path ?? GamePath.Of( [l.A, l.B], [l.Normal, l.Normal], null )) is not { } path ) return;
		// the texture keeps its size: the shader multiplies its way along the rope by the line's length over the rope's own (0x1439b3350's last lines)
		float own = 0; for ( int i = FirstJoint + 1; i < rope.Model.Length; i++ ) own += (rope.Model[i].Translation - rope.Model[i - 1].Translation).Length();
		var points = Points( path, rope.Bones.Length - FirstJoint, StartOffset * MeshSetModelLoader.MetresToUnits, EndOffset * MeshSetModelLoader.MetresToUnits ); float length = 0; for ( int i = 1; i < points.Length; i++ ) length += (points[i] - points[i - 1]).Length();
		var pose = new MotionClip { Frames = [Frames( rope, points )] };
		var model = MeshSetModelLoader.Make( mount, Model, $"mount://{mount.Ident}/{Model}_laid{++made}.vmdl", stiff: _ => pose, on: rope, laid: (own > 0 ? length / own : 1, Scale) );
		var go = new GameObject( GameObject, true, "rope" ) { NetworkMode = NetworkMode.Never, WorldTransform = new Transform( l.A ) };
		drawn = go.AddComponent<ModelRenderer>(); drawn.Model = model; LiftedMaterials.Settle( mount, drawn );
	}

	/// <summary>Where the joints go: evenly by the share of the line, less the bare ends (0x143921b70). Metres from the line's start, the game's axes.</summary>
	static Metres[] Points( GamePath path, int count, float start, float end )
	{
		float from = start / path.Length, to = 1 - end / path.Length; var first = path.At( 0 ); var points = new Metres[count];
		for ( int i = 0; i < count; i++ ) { var v = (path.At( from + (to - from) * i / (count - 1) ) - first) / MeshSetModelLoader.MetresToUnits; points[i] = new( v.y, v.z, v.x ); }
		return points;
	}

	/// <summary>
	/// How each joint stands (0x1439b3350): along the curve through the points, as steep as it is half way to the joint before (Catmull-Rom), and
	/// turned about it as little as may be: the last joint's side, put square again. The rope's own Y runs along it.
	/// </summary>
	static System.Numerics.Matrix4x4[] Frames( Skeleton rope, Metres[] p )
	{
		var frames = new System.Numerics.Matrix4x4[rope.Bones.Length]; Array.Fill( frames, System.Numerics.Matrix4x4.Identity ); Metres side = default;
		for ( int i = 0; i < p.Length; i++ )
		{
			Metres back;
			if ( i == 0 )
			{
				back = Metres.Normalize( p[0] - p[1] ); side = Metres.Cross( back, Metres.UnitY );
				side = side.Length() > 1e-4f ? Metres.Normalize( side ) : Metres.UnitX;   // straight up or down the game has no side here; ours
			}
			else
			{
				var (a, b) = (p[i - 1], p[i]); var before = i > 1 ? p[i - 2] : 2 * a - b; var after = i < p.Length - 1 ? p[i + 1] : 2 * b - a;
				back = -Metres.Normalize( 0.5f * (b - before + (2 * before - 5 * a + 4 * b - after) + 0.75f * (3 * a - before - 3 * b + after)) );
			}
			var up = Metres.Cross( side, back ); if ( i > 0 ) side = Metres.Cross( back, up );
			// The game turns the rope's Y backwards and its Z over (a mirror); its rings are flat, so Y forwards is the same thing without one
			var (x, y, z) = (Metres.Normalize( side ), -back, -Metres.Normalize( up ));
			frames[FirstJoint + i] = new( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, p[i].X, p[i].Y, p[i].Z, 1 );
		}
		return frames;
	}

	/// <summary>One of a level's ropes, on its line.</summary>
	internal static void Put( CatalystMount mount, PamGameSplineEntity line, GameSplineRope rope )
	{
		var c = line.GameObject.AddComponent<PamGameSplineRenderEntity>( false ); (c.Mount, c.Spline, c.Model, c.StartOffset, c.EndOffset, c.Scale) = (mount, line, rope.Mesh, rope.StartOffset, rope.EndOffset, rope.Scale); c.Enabled = true;
	}
}
