using System;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;
using SysMatrix = System.Numerics.Matrix4x4;
using SysQuat = System.Numerics.Quaternion;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// One security camera's head (<see cref="SecurityCamera"/>): at rest it points as the zone sets it; a player in its scan volume whom the
/// lens can see is followed, told it is scanning, and after the scan delay that they are clear (nobody is wanted before the story); losing
/// them, it turns back. After its verdict it turns back to rest as well, until it has lost them and found them again. Its glow, small
/// light and beeping follow its state's timeline (<see cref="SecurityCamera.Look"/>). Speeds, delays, volume, lines and looks are the game's. Ours: the lens is taken 0.3 m before the head's middle and the
/// player's eyes 1.6 m over their feet; the head turns about its own middle; while turning it plays the movement sound for as long as the
/// turn will take.
/// </summary>
[Alias( "Catalyst.CatalystSecurityCamera" )]
public sealed class CatalystSecurityCamera : Component
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	internal SecurityCamera Data; internal CatalystMount Mount; internal Func<string, Task<Model>> Load;

	GameObject head; SysQuat turn, rest; SysVec3 pivot; bool seen, said, cleared; float inside = -1, watched, quiet; TimeUntil turning;
	SecurityCamera.Look playing; float played, beepClock; PointLight lamp; readonly System.Collections.Generic.List<(ModelRenderer Renderer, int Part)> parts = new();
	readonly System.Collections.Generic.List<(Material Material, int Part)> glows = new(); RealTimeUntil dressing;

	protected override void OnStart()
	{
		var r = Data.Rest; pivot = r.Translation; r.Translation = SysVec3.Zero; rest = turn = SysQuat.Normalize( SysQuat.CreateFromRotationMatrix( r ) );
		head = new GameObject( GameObject, true, "head" ) { NetworkMode = NetworkMode.Never }; Place();
		for ( int i = 0; i < Data.Head.Length; i++ ) _ = Dress( Data.Head[i].Blueprint, Data.Head[i].Local, i );
		// the small light, off until a state turns it on
		if ( Data.Light is { } l )
		{
			var go = new GameObject( head, true, "lamp" ) { NetworkMode = NetworkMode.Never }; go.LocalPosition = MeshSetModelLoader.ToSbox( l.Transform.Translation ) * Metre;
			lamp = go.AddComponent<PointLight>(); lamp.Radius = MathF.Max( l.AttenuationRadius, 0.05f ) * Metre; lamp.Shadows = false; lamp.Enabled = false;
		}
	}

	async Task Dress( string blueprint, SysMatrix local, int part )
	{
		var model = await Load( blueprint ); if ( model is null || model.IsError || !head.IsValid() ) return;
		var go = new GameObject( head, true, blueprint[(blueprint.LastIndexOf( '/' ) + 1)..] ) { NetworkMode = NetworkMode.Never }; go.LocalTransform = CatalystLevel.ToTransform( local );
		var renderer = go.AddComponent<ModelRenderer>(); renderer.Model = model; LiftedMaterials.Settle( Mount, renderer ); parts.Add( (renderer, part) );
	}

	/// <summary>Its own copies of the materials that glow, as they become ready (the shaders compile one by one).</summary>
	void Glows()
	{
		if ( !dressing ) return; dressing = 0.5f;
		foreach ( var (renderer, part) in parts )
		{
			if ( !renderer.IsValid() || renderer.Model is not { } model ) continue; var materials = model.Materials.ToArray();
			for ( int i = 0; i < materials.Length; i++ )
			{
				var now = renderer.Materials.GetOverride( i ); if ( now is not null && glows.Any( g => g.Material == now ) ) continue;
				if ( LiftedMaterials.OwnGlow( now ?? materials[i] ) is not { } own ) continue; renderer.Materials.SetOverride( i, own ); glows.Add( (own, part) );
			}
		}
	}

	/// <summary>The state's look: the glow of body and lamp, the small light.</summary>
	void Show( float dt )
	{
		bool Flag( SecurityCamera.Role r ) => r switch { SecurityCamera.Role.Calm => true, SecurityCamera.Role.Seen => seen, SecurityCamera.Role.Scanning => seen && !cleared, SecurityCamera.Role.Cleared => cleared, _ => false };   // nobody is wanted before the story; no alarm
		var look = Data.Looks.FirstOrDefault( l => l.Holds( Flag ) ); if ( look != playing ) { playing = look; played = 0; } else played += dt; if ( look is null ) return;
		float t = look.Loop && look.Length > 0 ? played % look.Length : MathF.Min( played, look.Length );
		Glows();
		foreach ( var (material, part) in glows )
		{
			var keys = part == Data.BodyPart ? look.Body : part == Data.LampPart ? look.Lamp : null;
			if ( SecurityCamera.Look.At( keys, t ) is { } c ) LiftedMaterials.Set( material, LiftedMaterials.Glow, new Vector4( c.X, c.Y, c.Z, 1 ) );
		}
		if ( lamp.IsValid() && Data.Light is { } l )
		{
			if ( look.Light is { } on ) lamp.Enabled = on;
			float k = (look.Intensity?.Evaluate( t ) ?? 1) * (look.Dimmer?.Evaluate( t ) ?? 1) * Bright( l );
			lamp.LightColor = new Color( l.Color.X * k, l.Color.Y * k, l.Color.Z * k, 1 );
		}
	}

	/// <summary>How bright the level makes a light of the game's units; given by the level.</summary>
	internal Func<LightPlacement, float> Bright = _ => 1;

	/// <summary>While it sees the player: the sequence's beeps, at their moments of its loop.</summary>
	void Beep( float dt )
	{
		if ( !seen || Data.Beeper is null || Data.BeepTimes.Length == 0 || Data.BeepLoop <= 0 ) { beepClock = 0; return; }
		float was = beepClock; beepClock += dt;
		foreach ( var at in Data.BeepTimes )
			for ( float k = MathF.Floor( was / Data.BeepLoop ); k <= MathF.Floor( beepClock / Data.BeepLoop ); k++ )
			{
				float when = k * Data.BeepLoop + at; if ( when < was || when >= beepClock ) continue;
				Scene.GetSystem<FrostbiteOneShots>()?.Play( Mount, Data.Beeper, Data.BeepEvent, Where, within: 40 );
			}
	}

	/// <summary>The head's place now, the game's axes: its turn about the pole's top, on the prefab.</summary>
	SysMatrix Head { get { var m = SysMatrix.CreateFromQuaternion( turn ); m.Translation = pivot; return m * Data.Transform; } }

	void Place() { if ( head.IsValid() ) head.WorldTransform = CatalystLevel.ToTransform( Head ); }

	protected override void OnUpdate()
	{
		float dt = Time.Delta; if ( dt <= 0 || Data is null ) return;
		var world = Head; var at = world.Translation;
		// the nearest player within the prefab's sphere; nothing to do beyond it (its look-at entity is off there)
		var player = Scene.GetAllComponents<PlayerController>().Select( p => p.GameObject ).Where( g => g.IsValid() )
			.Select( g => (Who: g, Eyes: new SysVec3( g.WorldPosition.y, g.WorldPosition.z, g.WorldPosition.x ) / Metre + new SysVec3( 0, 1.6f, 0 )) )
			.Where( p => SysVec3.Distance( p.Eyes, at ) < Data.Reach ).OrderBy( p => SysVec3.Distance( p.Eyes, at ) ).FirstOrDefault();
		bool near = player.Who is not null;

		// in the scan volume, with the head's axes as they are now; the lens looks after the sight delay
		bool inVolume = near && SysMatrix.Invert( world, out var back ) && Data.Inside( SysVec3.Transform( player.Eyes - new SysVec3( 0, 1.6f, 0 ), back ) ) | Data.Inside( SysVec3.Transform( player.Eyes, back ) );
		inside = inVolume ? (inside < 0 ? 0 : inside + dt) : -1;
		bool sees = inside >= Data.SightDelay && Clear( at, player.Eyes, player.Who );

		if ( sees && !seen ) { said = false; watched = 0; if ( quiet <= 0 ) { Say( Data.Scanning ); quiet = Data.Cooldown; } }
		if ( !sees ) { watched = 0; cleared = false; } else if ( (watched += dt) >= Data.ScanDelay && !said ) { said = cleared = true; Say( Data.Clear ); }   // nobody is wanted before the story
		seen = sees; quiet -= dt; Show( dt ); Beep( dt );

		// following whom it sees, else back to the preset
		var want = rest; float speed = Data.BackSpeed;
		if ( sees && !cleared ) { var to = SysVec3.Transform( player.Eyes - at, SysQuat.Inverse( Rotation( Data.Transform ) ) ); want = Look( to ); speed = Data.Speed; }
		float angle = Angle( turn, want );
		if ( angle > 0.05f )
		{
			float step = MathF.Min( 1, speed * dt / angle ); turn = SysQuat.Normalize( SysQuat.Slerp( turn, want, step ) ); Place();
			if ( angle > 2 && turning <= 0 && Data.Turning is not null ) { float lasts = angle / MathF.Max( speed, 1 ); turning = lasts; Scene.GetSystem<FrostbiteOneShots>()?.Play( Mount, Data.Turning, SoundGraph.Start, Where, until: (lasts, SoundGraph.Stop) ); }
		}
	}

	Vector3? Where() => head.IsValid() ? head.WorldPosition : null;

	void Say( string line )
	{
		if ( line is null || Data.Speaker is null ) return;
		Scene.GetSystem<FrostbiteOneShots>()?.Play( Mount, Data.Speaker, SoundGraph.Start, Where, asset: (Data.SpeakerAsset, line), within: 60 );
	}

	/// <summary>Whether the lens sees the eyes: nothing solid between.</summary>
	bool Clear( SysVec3 at, SysVec3 eyes, GameObject who )
	{
		var forward = SysVec3.Normalize( new SysVec3( Head.M31, Head.M32, Head.M33 ) ); var lens = at + forward * 0.3f;
		Vector3 S( SysVec3 v ) => MeshSetModelLoader.ToSbox( v ) * Metre;
		var tr = Scene.Trace.Ray( S( lens ), S( eyes ) ).IgnoreGameObjectHierarchy( GameObject ).IgnoreGameObjectHierarchy( who.Root ).WithoutTags( "trigger", "npc", "ragdoll", "debris", CatalystLevel.Invisible ).Run();
		return !tr.Hit;
	}

	static SysQuat Rotation( SysMatrix m ) { m.Translation = SysVec3.Zero; var s = new SysVec3( new SysVec3( m.M11, m.M12, m.M13 ).Length(), new SysVec3( m.M21, m.M22, m.M23 ).Length(), new SysVec3( m.M31, m.M32, m.M33 ).Length() );
		m.M11 /= s.X; m.M12 /= s.X; m.M13 /= s.X; m.M21 /= s.Y; m.M22 /= s.Y; m.M23 /= s.Y; m.M31 /= s.Z; m.M32 /= s.Z; m.M33 /= s.Z; return SysQuat.Normalize( SysQuat.CreateFromRotationMatrix( m ) ); }

	/// <summary>The turn that has the lens (its +Z) along a direction, its top up.</summary>
	static SysQuat Look( SysVec3 forward )
	{
		if ( forward.LengthSquared() < 1e-6f ) return SysQuat.Identity; var z = SysVec3.Normalize( forward ); var up = MathF.Abs( z.Y ) > 0.99f ? SysVec3.UnitZ : SysVec3.UnitY;
		var x = SysVec3.Normalize( SysVec3.Cross( up, z ) ); var y = SysVec3.Cross( z, x );
		var m = new SysMatrix( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1 ); return SysQuat.Normalize( SysQuat.CreateFromRotationMatrix( m ) );
	}

	static float Angle( SysQuat a, SysQuat b ) { float d = MathF.Min( MathF.Abs( SysQuat.Dot( a, b ) ), 1 ); return 2 * MathF.Acos( d ) * 180 / MathF.PI; }
}
