using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The effects that stand in the city and go on by themselves, 7,355 of them: smoke out of shafts, mist, specks of dust in the light, blossoms,
// leaks and fountains, sparks. How far off each can be seen, how many of a kind there may be and how long it has been going on when one comes to
// it is the game's. Only those that are near enough are there at all, and what nobody looks at stands still meanwhile, as in the game
// (PauseSimulationWhenCulled). How many there may be altogether is ours.
public sealed partial class CatalystEffects
{
	[ConVar( "mec_effects", Saved = true, Help = "How many of the city's own effects go on at the same time, 0 for none" )] public static int AtOnce { get; set; } = 90;

	sealed class Standing { public string Effect; public Vector3 At, X, Y, Z; public float Scale; public Carrier Carrier; public System.Numerics.Matrix4x4 World; public Known Known; public Playing Goes; public float Far; }
	readonly Dictionary<string, List<Standing>> places = new(); int standing; RealTimeUntil looks; bool rolls; CatalystMount cityOf; ClothWind wind;

	/// <summary>What stands in a part of the city that has been loaded.</summary>
	internal void Put( CatalystMount host, string part, List<PlacedEffect> effects )
	{
		Take( part ); if ( effects is null || effects.Count == 0 ) return; cityOf = host; looks = 0;
		places[part] = effects.Select( e => { var s = new Standing { Effect = e.Effect, Carrier = e.Carrier, World = e.Transform }; Lay( s, e.Transform ); return s; } ).ToList();
	}

	static void Lay( Standing s, System.Numerics.Matrix4x4 m )
	{
		Vector3 Row( float x, float y, float z ) => MeshSetModelLoader.ToSbox( new SysVec3( x, y, z ) ); var (a, b, c) = (Row( m.M11, m.M12, m.M13 ), Row( m.M21, m.M22, m.M23 ), Row( m.M31, m.M32, m.M33 ));
		s.Scale = MathF.Pow( MathF.Max( a.Length * b.Length * c.Length, 1e-6f ), 1 / 3f ); (s.X, s.Y, s.Z) = (a.Normal, b.Normal, c.Normal); s.At = Row( m.M41, m.M42, m.M43 ) * Metre;
	}

	/// <summary>That part is gone, and all that stood in it.</summary>
	internal void Take( string part ) { exclusions.Remove( part ); if ( !places.Remove( part, out var all ) ) return; foreach ( var s in all ) Rests( s ); }
	void Rests( Standing s ) { if ( s.Goes is not { } p ) return; s.Goes = null; End( p ); p.Stop(); if ( playing.Remove( p ) ) standing--; }

	/// <summary>Four times a second: which of them are near enough, the nearest first, and which of those anybody can see.</summary>
	void Stand()
	{
		if ( places.Count == 0 || !looks || Scene.Camera is not { } camera || !camera.IsValid() || Application.IsHeadless ) return; looks = 0.25f; var eye = camera.WorldPosition; var ahead = camera.WorldRotation.Forward; var near = new List<Standing>();
		float half = MathF.Cos( MathF.Min( camera.FieldOfView * 0.5f * 1.35f + 8, 89 ) * MathF.PI / 180 );
		foreach ( var all in places.Values ) foreach ( var s in all )
		{
			s.Far = s.At.Distance( eye ) / Metre; if ( s.Far > 400 ) { if ( s.Goes is not null ) Rests( s ); continue; }
			// it has to be read before it can be said how far off it is seen
			if ( s.Known is null ) { if ( s.Far > 150 ) continue; s.Known = Get( cityOf, s.Effect ); } if ( !s.Known.Read.IsCompletedSuccessfully || s.Known.Read.Result is not { Parts.Count: > 0 } fx ) continue;
			float most = fx.Cull > 0 ? fx.Cull : 120; if ( s.Far > most * (s.Goes is null ? 1 : 1.08f) ) { if ( s.Goes is not null ) Rests( s ); continue; } near.Add( s );
		}
		near.Sort( ( a, b ) => a.Far.CompareTo( b.Far ) ); var kinds = new Dictionary<string, int>(); int left = AtOnce, begun = 0;
		foreach ( var s in near )
		{
			int n = kinds.GetValueOrDefault( s.Effect ); if ( left <= 0 || n >= s.Known.Read.Result.AtOnce ) { if ( s.Goes is not null ) Rests( s ); continue; } kinds[s.Effect] = n + 1; left--;
			if ( s.Goes is null )
			{
				// not all in one frame: each has a few seconds to go through first
				if ( begun >= 6 ) { looks = 0; continue; } begun++; var p = new Playing { Effect = s.Known, At = s.At, X = s.X, Y = s.Y, Z = s.Z, Scale = s.Scale, Stands = true, Host = cityOf }; if ( s.Carrier is { } c ) { var (place, size) = (s.World, s.Scale); p.Where = () => Carried( c, place ); }
				s.Goes = p; playing.Add( p ); standing++;
			}
			var to = s.Goes.At - eye; bool seen = s.Far < 12 || Vector3.Dot( to.Normal, ahead ) > half; if ( s.Goes.Asleep == seen ) { s.Goes.Asleep = !seen; if ( s.Goes.Drawn is { } d ) d.RenderingEnabled = seen; foreach ( var l in s.Goes.Lamps ?? [] ) if ( l.Lamp.IsValid() ) l.Lamp.Enabled = seen; }
		}
	}
	static Transform? Carried( Carrier c, System.Numerics.Matrix4x4 world ) => CatalystLevel.ToTransform( c.Place( world ) ).WithScale( 1 );

	/// <summary>It has been going on before anybody came (PreRoll).</summary>
	void Rolls( Playing p, Emitter e )
	{
		var r = e.Look.Recipe; if ( r.PreRoll <= 0 || r.Ribbon ) return; rolls = true; float step = MathF.Max( r.PreRoll / 24, 0.05f ); for ( float t = 0; t < r.PreRoll; t += step ) Step( p, e, step ); rolls = false;
	}
	/// <summary>How an emitter lies. A light cone runs along its upward axis, as all does that is thrown out of it.</summary>
	static void Lies( Playing p, Emitter e ) { var m = e.Look.Recipe.Place; Vector3 Axis( float x, float y, float z ) => (p.X * x + p.Y * y + p.Z * z).Normal; (e.Aside, e.Upward, e.Ahead) = (Axis( m.M11, m.M12, m.M13 ), Axis( m.M21, m.M22, m.M23 ), Axis( m.M31, m.M32, m.M33 )); e.Faces = e.Upward; }

	/// <summary>The city's wind at a place, for what drifts in it: the same that moves the flags.</summary>
	Vector3 Wind( Vector3 at )
	{
		if ( cityOf?.Frostbite is null ) return default; wind ??= ClothWind.Read( cityOf.Frostbite, "levels/sp/sp_maincity/sp_maincity" ); var (sin, cos) = MathF.SinCos( wind.Direction * MathF.PI / 180 ); double t = Time.Now * 0.1 * wind.VariationRate - (at.x * cos + at.y * sin) / Metre * 0.05;
		return new Vector3( cos, sin, 0 ) * (wind.Strength * (1 + wind.Variation * 0.5f * (0.6f * (float)Math.Sin( t ) + 0.4f * (float)Math.Sin( t * 2.3 + 1.3 ))) * Metre);
	}
}
