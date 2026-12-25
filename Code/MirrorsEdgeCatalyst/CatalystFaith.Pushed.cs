using System;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// What the game does about things that move (traced 2026-12-24): a push. She is no physics object: what moves into her capsule moves her out of the
// way. Her capsule's contacts (Collision Filter 1) each add normal x depth where they overlap (0x142f27350, MovementSystem.EncroachmentDelta), and the
// drivers with AvoidEncroachment (walking, crouch, slide, falls; not the uncontrolled slide's) go that far first, swept by her capsule, before their
// own way (0x142f445b0) - and their velocity leaves it out (0x142f10f40). For what moves by itself or is heavier than she is (which contacts the
// filter lets through is not read; characters are left out here).
// What carries her along is not the game's: Code/Compat/Sbox/FaithLayer.MovingThings.cs.
public sealed partial class CatalystFaithMode
{
	string gripNote = "-";

	/// <summary>Whether a thing moves her rather than she it: a loose one lighter than she is does not (ours).</summary>
	bool Carries( GameObject thing ) { var body = thing.GetComponentInParent<Rigidbody>(); return body is null || !body.MotionEnabled || body.Mass > Controller.BodyMass; }

	/// <summary>Out of the way of what has moved into her: normal x depth for each thing (the deepest place along her capsule), swept against all else.</summary>
	void Pushed()
	{
		if ( Controller is null || airborne && (arc is null || springboarding) || slip is Slips.Start or Slips.Slide || pair is not null ) return;
		var here = WorldPosition; if ( !Sweep( here, here + Vector3.Up * 0.01f ).Run().StartedSolid ) return;
		float r = Controller.BodyRadius, h = low ? Controller.DuckedHeight : Controller.BodyHeight;
		foreach ( var hit in Sweep( here, here + Vector3.Up * 0.01f ).RunAll() )
		{
			if ( !hit.StartedSolid || hit.Body is not { } body || !body.IsValid() || body.BodyType == PhysicsBodyType.Static || !hit.GameObject.IsValid() || hit.GameObject.Tags.HasAny( "npc", "player" ) || !Carries( hit.GameObject ) ) { gripNote = $"leaves {hit.GameObject?.Name} alone: solid {hit.StartedSolid}, {hit.Body?.BodyType}"; continue; }
			float deepest = 0; var clear = Vector3.Zero;
			for ( int i = 0; i <= 8; i++ )
			{
				var at = WorldPosition + Vector3.Up * MathX.Lerp( r + Skin, MathF.Max( r + Skin, h - r ), i / 8f ); var away = at - body.FindClosestPoint( at ); float far = away.Length;
				if ( far > 1e-3f && r - far > deepest ) { deepest = r - far; clear = away / far; }
			}
			if ( deepest <= 0 ) { gripNote = $"inside {hit.GameObject.Name}"; continue; }   // not known which way is out
			var from = WorldPosition; var tr = Sweep( from, from + clear * (deepest + 0.06f) ).IgnoreGameObjectHierarchy( MovesWith( hit.GameObject ) ).Run();
			if ( tr.StartedSolid ) { gripNote = $"between {hit.GameObject.Name} and {tr.GameObject?.Name}"; continue; }
			WorldPosition = tr.EndPosition; if ( lastPlace is { } l ) lastPlace = l + (tr.EndPosition - from);
			gripNote = $"pushed {(tr.EndPosition - from).Length / Metre:0.000} m by {hit.GameObject.Name}";
		}
	}

	/// <summary>The object that moves a part of a thing: its rigid body's, else the part itself.</summary>
	static GameObject MovesWith( GameObject part ) => part.GetComponentInParent<Rigidbody>()?.GameObject ?? part;
}
