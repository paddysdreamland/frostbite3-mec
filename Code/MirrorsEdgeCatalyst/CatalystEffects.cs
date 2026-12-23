using System;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;
using Vec = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Plays Catalyst's effects: dust off a wall, the puff of a blow, splinters. What there is of them and how it moves is the game's
/// (<see cref="FxRecipe"/>). Left out so far: what bends the picture behind it (the distortion shaders), ribbons and points.
/// </summary>
[Alias( "Catalyst.CatalystEffects" )]
public sealed partial class CatalystEffects : GameObjectSystem<CatalystEffects>
{
	const float Metre = MeshSetModelLoader.MetresToUnits; public const string Shader = "shaders/mec/particle.shader";
	/// <summary>Seconds a frame lasts that a particle is drawn out over while it moves. Ours: the game takes the length of its own frames.</summary>
	const float Shutter = 1 / 60f;

	internal sealed class Look { public FxRecipe Recipe; public Material Material, Bends; public RenderAttributes Attributes, Bent; public Model Model; public bool Flat => Material is not null || Bends is not null; }
	internal sealed class Known { public Task<FxEffect> Read; public List<Look> Looks; }
	internal struct Particle { public Vector3 At, Goes; public float Age, Lives, Size, Turn, Turns, Frame, Falls; public Color Colour; public float ChanceA, ChanceB; public bool FlipU, FlipV; public Vector3 Axis; public SceneObject Shown; public float Floor; public bool Lies; }
	internal sealed class Emitter { public Look Look; public List<Particle> All = new(); public float Age, Owed; public Vector3? Was; public Vector3 Now; public bool Goes;
		/// <summary>How far it is through its time, from 0 to 1; and how large the effect is put up.</summary>
		public float Through => Look.Recipe.Lasts > 0 ? Look.Recipe.Repeats ? Age / Look.Recipe.Lasts % 1 : MathF.Min( Age / Look.Recipe.Lasts, 1 ) : 1; public float Scale = 1; public Vector3 Faces, Aside, Upward, Ahead; }
	/// <summary>An effect that is going on. One that has no end of its own goes on until it is stopped.</summary>
	internal sealed class Playing
	{
		internal Known Effect; internal string Name; internal Vector3 At; internal float Waits; internal List<Emitter> Emitters; internal Drawn Drawn; internal List<(FxLight What, PointLight Lamp, float[] Chance)> Lamps; internal float Lit; internal Vector3 X, Y, Z; internal Func<Transform?> Where; internal bool Stopped, Stands, Asleep; internal float Scale = 1; internal readonly List<FrostbiteOneShots.Shot> Heard = new(); internal CatalystMount Host;
		/// <summary>The game writes a duration of 0 for what goes on until something stops it.</summary>
		internal bool Endless => Effect.Looks?.Any( l => l.Recipe.Lasts <= 0 || l.Recipe.Repeats ) == true;
		/// <summary>Nothing new comes of it any more; what is there lives out its time.</summary>
		public void Stop() { Stopped = true; foreach ( var h in Heard ) h?.Stop(); Heard.Clear(); }
	}

	static readonly Dictionary<string, Known> known = new( StringComparer.OrdinalIgnoreCase ); static ImpactEffects impacts; static Task<ImpactEffects> impactsRead; static CatalystMount of;
	internal static void Clear() { known.Clear(); broken.Clear(); impacts = null; impactsRead = null; of = null; }
	readonly List<Playing> playing = new(); static readonly Random random = new();

	public CatalystEffects( Scene scene ) : base( scene ) => Listen( Stage.FinishUpdate, 11, Update, "CatalystEffects" );

	static void Of( CatalystMount host ) { if ( of == host ) return; Clear(); of = host; }

	static Known Get( CatalystMount host, string name )
	{
		Of( host ); if ( known.TryGetValue( name, out var k ) ) return k; var fs = host.Frostbite; return known[name] = new() { Read = Background.Run( () => FxEffect.Read( fs, name ) ) };
	}

	/// <summary>Reads what will be wanted soon, so that the first blow has its puff as well.</summary>
	internal void Ready( CatalystMount host ) { if ( Application.IsHeadless || host?.Frostbite is not { } fs ) return; Of( host ); impactsRead ??= Background.Run( () => { var i = new ImpactEffects( fs ); foreach ( var (a, b) in new[] { (CatalystImpacts.Thrown, 0), (CatalystImpacts.Blow, CatalystImpacts.Head), (CatalystImpacts.Blow, CatalystImpacts.Body), (CatalystImpacts.LastBlow, CatalystImpacts.Head), (CatalystImpacts.LastBlow, CatalystImpacts.Body) } ) i.Of( a, b ); return i; } ); }

	/// <summary>The effect the game has for one material against another, at a place and in the direction of the blow.</summary>
	internal void Meet( CatalystMount host, int self, int other, Vector3 at, Vector3 into )
	{
		if ( Application.IsHeadless || host?.Frostbite is null || Far( at ) > Seen ) return; Ready( host ); if ( impacts is null && impactsRead.IsCompletedSuccessfully ) impacts = impactsRead.Result; if ( impacts is null ) return;
		var names = impacts.Of( self, other ); if ( names.Length == 0 ) names = impacts.Of( self, 0 ); foreach ( var n in names ) Play( host, n, at, into );
	}

	/// <summary>Metres from which on nothing more is seen of what happens once. Somebody is shot at from eighty.</summary>
	const float Seen = 110;

	/// <summary>Of each effect there can be so many at a time (MaxActiveInstanceCount, thirty for nearly all of them); one more takes the place of the oldest (ResetInstanceWhenStarted).</summary>
	void Room( CatalystMount host, string name )
	{
		int most = Get( host, name ).Read is { IsCompletedSuccessfully: true, Result: { AtOnce: > 0 and var own } } ? own : 30, n = 0; Playing oldest = null;
		foreach ( var p in playing ) if ( p.Name == name && !p.Stands ) { n++; oldest ??= p; } if ( n >= most && oldest is not null ) { End( oldest ); oldest.Stop(); playing.Remove( oldest ); }
	}

	/// <summary>Plays an effect. Its own upward axis goes in the direction given, which for a blow is the way it went.</summary>
	internal void Play( CatalystMount host, string name, Vector3 at, Vector3 into )
	{
		if ( Application.IsHeadless || host?.Frostbite is null || Far( at ) > Seen ) return; Room( host, name ); var y = into.IsNearZeroLength ? Vector3.Up : into.Normal; var x = MathF.Abs( y.z ) > 0.95f ? Vector3.Forward : Vector3.Up.Cross( y ).Normal; x = x.SubtractDirection( y ).Normal;
		playing.Add( new() { Effect = Get( host, name ), Name = name, At = at, X = x, Y = y, Z = x.Cross( y ), Host = host } );
	}

	/// <summary>Plays an effect that stays with something, a hand or a machine, and turns with it.</summary>
	internal Playing Follow( CatalystMount host, string name, Func<Transform?> where )
	{
		if ( Application.IsHeadless || host?.Frostbite is null || where() is not { } at || Far( at.Position ) > Seen ) return null; Room( host, name ); var p = new Playing { Effect = Get( host, name ), Name = name, Where = where, Host = host }; Lie( p, at ); playing.Add( p ); return p;
	}
	static void Lie( Playing p, Transform at ) => (p.At, p.X, p.Y, p.Z) = (at.Position, at.Rotation.Left, at.Rotation.Up, at.Rotation.Forward);

	/// <summary>What a lumen is for s&amp;box's lamps, as in the city (CatalystLevel.LumensScale).</summary>
	internal const float Lumen = 1f / 600f * 31.83f; const float Usual = 0.0262f;

	/// <summary>Its lights, which flicker up and go out with it.</summary>
	void Shines( Playing p, float dt )
	{
		if ( p.Lamps is null )
		{
			if ( !p.Effect.Read.IsCompletedSuccessfully || p.Effect.Read.Result is not { } fx ) return; p.Lamps = new(); if ( fx.Lights.Count == 0 || p.Stopped ) return;
			foreach ( var l in fx.Lights ) { var go = new GameObject( Scene, true, "fx light" ) { NetworkMode = NetworkMode.Never }; go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked; var lamp = go.AddComponent<PointLight>(); lamp.Shadows = false; lamp.Radius = l.Radius * Metre; lamp.LightColor = Color.Black; p.Lamps.Add( (l, lamp, [1]) ); }
		}
		if ( p.Lamps.Count == 0 ) return; p.Lit += dt; bool endless = p.Endless, any = false; float unit = Unit == 1 ? Usual : Unit;
		foreach ( var (l, lamp, chance) in p.Lamps )
		{
			if ( !lamp.IsValid() ) continue; float x = p.Lit / MathF.Max( l.Lasts, 0.02f ); if ( endless && !p.Stopped ) { int round = (int)x; x -= round; if ( chance.Length == 1 && (int)((p.Lit - dt) / MathF.Max( l.Lasts, 0.02f )) != round || p.Lit <= dt ) chance[0] = l.Least + (l.Most - l.Least) * random.NextSingle(); }
			if ( x >= 1 || p.Stopped ) { lamp.LightColor = Color.Black; continue; } any = true; var at = l.At; lamp.WorldPosition = p.At + (p.X * at.X + p.Y * at.Y + p.Z * at.Z) * Metre; lamp.LightColor = new Color( l.Colour.X, l.Colour.Y, l.Colour.Z ) * (l.Lumen * Lumen * unit * l.Now( x ) * chance[0]);
		}
		if ( !any ) Darkens( p );
	}
	static void Darkens( Playing p ) { foreach ( var l in p.Lamps ?? [] ) if ( l.Lamp.IsValid() ) l.Lamp.DestroyGameObject(); p.Lamps?.Clear(); }

	/// <summary>It has moved with what it is fixed to, and so have those of its particles that belong to it.</summary>
	static void Moved( Playing p )
	{
		if ( p.Where?.Invoke() is not { } now ) return; var (was, x, y, z) = (p.At, p.X, p.Y, p.Z); Lie( p, now ); if ( p.Emitters is null ) return;
		Vector3 Turn( Vector3 v ) => p.X * Vector3.Dot( v, x ) + p.Y * Vector3.Dot( v, y ) + p.Z * Vector3.Dot( v, z );
		foreach ( var e in p.Emitters ) if ( e.Look.Recipe.Local ) lock ( e.All ) for ( int i = 0; i < e.All.Count; i++ ) { var q = e.All[i]; q.At = p.At + Turn( q.At - was ); q.Goes = Turn( q.Goes ); e.All[i] = q; }
	}

	/// <summary>What is heard of it: as long as it goes on, again and again.</summary>
	void Sounds( Playing p )
	{
		if ( p.Stopped || !p.Effect.Read.IsCompletedSuccessfully || p.Effect.Read.Result is not { Sounds.Count: > 0 } fx || p.Heard.Count > 0 && p.Heard.Any( h => h is { Over: false } ) ) return;
		if ( p.Heard.Count > 0 && !p.Endless ) return; p.Heard.Clear(); foreach ( var s in fx.Sounds ) p.Heard.Add( Scene.GetSystem<FrostbiteOneShots>()?.Play( p.Host, s, SoundGraph.Start, () => p.At ) );
	}

	// ---- what falls to pieces ----

	sealed class Broken { public Task<Shards> Read; public Model[] Pieces; public int Made; }
	static readonly Dictionary<string, Broken> broken = new( StringComparer.OrdinalIgnoreCase );
	static Broken Pieces( CatalystMount host, string blueprint ) { Of( host ); if ( broken.TryGetValue( blueprint, out var b ) ) return b; var fs = host.Frostbite; return broken[blueprint] = new() { Read = Background.Run( () => Shards.Read( fs, blueprint ) ) }; }
	/// <summary>Has the pieces made ready, one with every frame, or it would stand still for a moment when something breaks.</summary>
	internal void Ready( CatalystMount host, IEnumerable<string> blueprints ) { if ( Application.IsHeadless || host?.Frostbite is null ) return; foreach ( var b in blueprints ) Pieces( host, b ); }
	static void Make( Broken b ) { if ( !b.Read.IsCompletedSuccessfully || b.Read.Result is not { } s ) return; b.Pieces ??= new Model[s.Parts.Count]; if ( b.Made >= b.Pieces.Length ) return; try { b.Pieces[b.Made] = of.LoadPart( s.Mesh, b.Made ); } catch ( Exception ex ) { Log.Warning( $"Catalyst: {s.Mesh}: {ex.Message}" ); } b.Made++; }

	/// <summary>
	/// The tag of what falls and lies on the ground but is in no player's way. A tag of the game's own does not do: whatever has a collider counts as
	/// solid besides, and what sandbox lets fall on solid things falls on players as well. So the scene gets one more rule, for this tag and players.
	/// The rules are the game's settings and shared, so it is a copy of them that gets it.
	/// </summary>
	const string Passable = "catalyst_debris";
	internal static void LetBy( GameObject thing ) { thing.Tags.Add( "debris" ); Passes( thing ); }

	/// <summary>Players go through it, and it through them (dead bodies, user 2026-12-19): the tag and the scene's rule for it, as for debris.</summary>
	internal static void Passes( GameObject thing )
	{
		thing.Tags.Add( Passable ); var pair = new Sandbox.Physics.CollisionRules.Pair( "player", Passable );
		if ( thing.Scene?.PhysicsWorld is not { CollisionRules: { Pairs: not null } rules } world || rules.Pairs.ContainsKey( pair ) ) return;
		if ( Json.Deserialize<Sandbox.Physics.CollisionRules>( Json.Serialize( rules ) ) is not { Pairs: not null } own ) return; own.Pairs[pair] = Sandbox.Physics.CollisionRules.Result.Ignore;
#pragma warning disable CS0612 // the only way from outside to have it work the pairs out again, which traces go by
		own.Clean();
#pragma warning restore CS0612
		world.CollisionRules = own;
	}

	/// <summary>It flies apart from where it was, each piece as fast as the game has it. How long they lie about is ours.</summary>
	internal void Shatter( CatalystMount host, string blueprint, Transform at )
	{
		if ( Application.IsHeadless || host?.Frostbite is null || Far( at.Position ) > 50 ) return; var b = Pieces( host, blueprint ); if ( !b.Read.IsCompletedSuccessfully || b.Read.Result is not { } s ) return; while ( b.Pieces is null || b.Made < b.Pieces.Length ) Make( b );
		Vector3 By( Vec v ) => MeshSetModelLoader.ToSbox( v ) * Metre; float Either() => random.NextSingle() * 2 - 1;
		for ( int i = 0; i < s.Parts.Count; i++ )
		{
			if ( b.Pieces[i] is not { IsError: false } model ) continue; var (place, goes) = s.Parts[i]; goes *= new Vec( 1 + s.Varies.X * Either(), 1 + s.Varies.Y * Either(), 1 + s.Varies.Z * Either() );
			var go = new GameObject( Scene, true, "shard" ) { NetworkMode = NetworkMode.Never, WorldTransform = new( at.PointToWorld( By( place ) ), at.Rotation ) }; go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked; LetBy( go ); var seen = go.AddComponent<ModelRenderer>(); seen.Model = model; LiftedMaterials.Settle( host, seen );
			var box = go.AddComponent<BoxCollider>(); box.Center = model.Bounds.Center; box.Scale = Vector3.Max( model.Bounds.Size, 0.4f ); var body = go.AddComponent<Rigidbody>(); body.MassOverride = 0.2f; body.EnableImpactDamage = false; body.Velocity = at.Rotation * By( goes ); body.AngularVelocity = new( s.Spins.X * Either(), s.Spins.Y * Either(), s.Spins.Z * Either() );
			go.AddComponent<TemporaryEffect>().DestroyAfterSeconds = 12;
		}
	}

	/// <summary>What a light of 1 in the game's units is in the frame: in the city it is exposed with it, anywhere else it is as bright as it would look there (ours).</summary>
	static float Unit = 1;
	/// <summary>The same for what is not drawn here: anywhere but in the city as if by the usual exposure.</summary>
	internal static float Light => Unit == 1 ? Usual : Unit;

	static float Far( Vector3 at ) => at.Distance( Sound.Listener.Position ) / Metre;

	static List<Look> Dress( CatalystMount host, FxEffect effect )
	{
		var looks = new List<Look>(); foreach ( var r in effect?.Parts ?? [] )
		{
			// Of those with a shader of their own most bend what is behind them, with colour on top or without. The Echo's triangles, lines and
			// ring have one that does what all the others do without. What the rest do is not done here.
			bool bends = r.Shader?.Contains( "distortion" ) == true, only = bends && !r.Shader.Contains( "color" ); if ( r.Shader is not null && !bends && !r.Shader.EndsWith( "/ss_fx_transparent_simple" ) ) continue;
			if ( r.Mesh is not null && !r.Type.EndsWith( "Quad" ) ) { try { if ( host.LoadModel( r.Mesh ) is { } m ) looks.Add( new() { Recipe = r, Model = m } ); } catch ( Exception ex ) { Log.Warning( $"Catalyst: {r.Mesh}: {ex.Message}" ); } continue; }
			if ( !r.Type.EndsWith( "Quad" ) && !r.Ribbon || r.Texture is null || host.LoadTexture( r.Texture ) is not { } picture ) continue;
			if ( bends && !r.Ribbon && r.Bends is not null && host.LoadTexture( r.Bends ) is { } normals )
			{
				var glass = Material.Create( "catalyst_bend_" + r.Name[(r.Name.LastIndexOf( '/' ) + 1)..], RefractShader ); foreach ( var flag in new[] { "translucent", "NoZPrepass", "DoNotCastShadows" } ) glass.Attributes.Set( flag, 1 ); var how = new RenderAttributes(); how.Set( "ParticlePicture", picture ); how.Set( "ParticleNormals", normals ); how.Set( "ParticleBends", r.BendsBy );
				RenderAttributes lit = null; var top = only ? null : Lit( r, picture, out lit ); looks.Add( new() { Recipe = r, Bends = glass, Material = top, Attributes = lit, Bent = how } ); continue;
			}
			if ( only ) continue;
			var material = Material.Create( "catalyst_fx_" + r.Name[(r.Name.LastIndexOf( '/' ) + 1)..], Shader ); foreach ( var flag in new[] { "translucent", "NoZPrepass", "DoNotCastShadows" } ) material.Attributes.Set( flag, 1 ); var own = new RenderAttributes(); own.Set( "ParticlePicture", picture ); looks.Add( new() { Recipe = r, Material = material, Attributes = own } );
		}
		return looks;
	}

	/// <summary>A life of 0 is one without an end: a light cone is one single picture that stays.</summary>
	const float Forever = 1e9f;
	const string RefractShader = "shaders/mec/refract.shader";
	static Material Lit( FxRecipe r, Texture picture, out RenderAttributes own )
	{
		var material = Material.Create( "catalyst_fx_" + r.Name[(r.Name.LastIndexOf( '/' ) + 1)..], Shader ); foreach ( var flag in new[] { "translucent", "NoZPrepass", "DoNotCastShadows" } ) material.Attributes.Set( flag, 1 ); own = new RenderAttributes(); own.Set( "ParticlePicture", picture ); return material;
	}

	void Update()
	{
		Stand();
		foreach ( var b in broken.Values ) if ( b.Read.IsCompleted && (b.Pieces is null || b.Made < b.Pieces.Length) ) { Make( b ); break; }
		float dt = MathF.Min( Time.Delta, 0.1f ); if ( dt <= 0 ) return; if ( playing.Count > 0 ) { var city = Scene.GetAllComponents<CatalystLevel>().FirstOrDefault(); Unit = city?.UnitScale ?? 1; FxValue.Day = city is null ? 0.5f : city.Hour / 24; }
		for ( int i = playing.Count - 1; i >= 0; i-- )
		{
			var p = playing[i]; bool over = false; if ( p.Asleep ) continue; Moved( p ); Sounds( p ); Shines( p, dt );
			if ( p.Emitters is null )
			{
				if ( p.Effect.Read.IsFaulted || (p.Waits += dt) > 1 && !p.Stands ) over = true;       // it would come too late
				else if ( p.Effect.Read.IsCompleted ) { p.Effect.Looks ??= Dress( of, p.Effect.Read.Result ); p.Emitters = p.Effect.Looks.Select( l => new Emitter { Look = l, Scale = p.Scale } ).ToList(); foreach ( var e in p.Emitters ) { Lies( p, e ); if ( p.Stands ) Rolls( p, e ); } }
			}
			if ( p.Emitters is not null ) { over = true; foreach ( var e in p.Emitters ) { if ( p.Where is not null ) Lies( p, e ); over &= !Step( p, e, dt ); } if ( !over && p.Drawn is null && p.Emitters.Any( e => e.Look.Flat ) ) p.Drawn = new( Scene.SceneWorld, p.Emitters ); p.Drawn?.Grow(); }
			// what is heard of it is mostly longer than what is seen, and goes on to its own end
			if ( over ) { End( p ); if ( p.Stopped || p.Stands || p.Endless ) p.Stop(); else p.Heard.Clear(); playing.RemoveAt( i ); }
		}
	}

	static void End( Playing p ) { Darkens( p ); p.Drawn?.Delete(); p.Drawn = null; foreach ( var e in p.Emitters ?? [] ) foreach ( var q in e.All ) q.Shown?.Delete(); }
	public override void Dispose() { foreach ( var p in playing ) End( p ); playing.Clear(); base.Dispose(); }

	/// <summary>False once there is nothing left of it and nothing more to come.</summary>
	bool Step( Playing p, Emitter e, float dt )
	{
		var r = e.Look.Recipe; dt *= r.Tempo; var blows = r.Wind > 0 ? Wind( p.At ) : default; float windy = blows.Length / Metre; lock ( e.All )
		{
			for ( int i = e.All.Count - 1; i >= 0; i-- )
			{
				var q = e.All[i]; q.Age += dt; if ( q.Age >= q.Lives ) { q.Shown?.Delete(); e.All.RemoveAt( i ); continue; } float life = q.Age / q.Lives, speed = q.Goes.Length / Metre;
				if ( r.Shakes > 0 ) q.Goes += Vector3.Random * (r.Shakes * r["Turbulance"].At( life, speed, 1 ) * Metre * MathF.Sqrt( dt ));
				if ( q.Lies ) { e.All[i] = q; continue; }
				q.Goes += Vector3.Down * (q.Falls * r["Gravity"].At( life, speed, q.ChanceA ) * Metre * dt); if ( r.Pushed != default ) q.Goes += (p.X * r.Pushed.X + p.Y * r.Pushed.Y + p.Z * r.Pushed.Z) * (Metre * dt); q.Goes *= MathF.Exp( -r.Drag * r["AirResistance"].At( life, speed, q.ChanceB ) * dt ); q.At += q.Goes * dt; if ( r.Wind > 0 ) q.At += blows * (r.Wind * (1 - r.WindLess * q.ChanceB) * dt);
				if ( r.Rests && q.At.z < q.Floor ) { q.At.z = q.Floor; if ( q.Goes.z < -0.6f * Metre ) q.Goes = new( q.Goes.x * 0.6f, q.Goes.y * 0.6f, -q.Goes.z * r.Bounces ); else { q.Goes = default; q.Lies = true; } }
				q.Turn += q.Turns * r["UpdateRotation"].At( life, speed, q.ChanceA ) * dt; q.Frame += r.OverLife ? r.FrameSpeed * r.Frames * dt / q.Lives : r.FrameSpeed * dt; e.All[i] = q;
			}

			if ( r.Ribbon ) { Trails( p, e, dt ); return e.All.Count > 1 || !p.Stopped; }
			bool endless = r.Lasts <= 0 || r.Repeats; float left = p.Stopped ? 0 : endless ? dt : MathF.Min( dt, r.Lasts - e.Age ); e.Age += dt;
			// so many at once, and no more than it would have made in time
			if ( left > 0 ) { e.Owed = MathF.Min( e.Owed + r.Rate * r["SpawnRate"].At( 0, 0, random.NextSingle(), 1, e.Through, windy ) * left, r.Most ); for ( ; e.Owed >= 0.999f && e.All.Count < r.Most; e.Owed-- ) e.All.Add( New( p, e.Look, e.Through ) ); }
			if ( r.Excluded && exclusions.Count > 0 ) Exclude( e );
			if ( e.Look.Model is not null && !rolls ) Show( e );
			return e.All.Count > 0 || !p.Stopped && (endless || e.Age < r.Lasts);
		}
	}

	/// <summary>Leaves a particle behind every so far along the way it has gone; the ribbon is drawn through them and up to where it is.</summary>
	void Trails( Playing p, Emitter e, float dt )
	{
		var r = e.Look.Recipe; e.Age += dt; var now = p.At; e.Goes = !p.Stopped; e.Now = now; if ( p.Stopped ) return; if ( e.Was is not { } was ) { e.Was = now; e.All.Add( New( p, e.Look ) ); return; }
		float way = now.Distance( was ), rate = r.Rate * r["SpawnRibbonRate"].At( 0, 0, random.NextSingle() ), due = r.ByWay ? way / Metre * rate : dt * rate; if ( due <= 0 ) return; float first = 1 - e.Owed; e.Owed += due;
		for ( float at = first; e.Owed >= 1; e.Owed--, at++ ) { var q = New( p, e.Look ); float share = Math.Clamp( at / due, 0, 1 ); q.At = q.At - now + Vector3.Lerp( was, now, share ); q.Age = dt * (1 - share); e.All.Add( q ); if ( e.All.Count > r.Most ) e.All.RemoveAt( 0 ); }
		e.Was = now;
	}

	Particle New( Playing p, Look look, float through = 1 )
	{
		var r = look.Recipe; float C() => random.NextSingle(); float V( string step ) => r[step].At( 0, 0, C(), 1, through );
		Vector3 World( SysVec3 v, bool point ) { v = point ? SysVec3.Transform( v, r.Place ) : SysVec3.TransformNormal( v, r.Place ); return p.X * v.X + p.Y * v.Y + p.Z * v.Z; }
		var place = r["SpawnPosition"].Place( random ); var way = r["SpawnDirection"].IsPlace ? r["SpawnDirection"].Place( random ) : SysVec3.UnitY; if ( way.LengthSquared() > 0 ) way = SysVec3.Normalize( way ); if ( place.LengthSquared() > 0.000001f ) way = SysVec3.Lerp( way, SysVec3.Normalize( place ), r.FromMiddle );
		var tint = SysVec3.Lerp( r.ColourA, r.ColourB, C() ) * r.Colour * (r["UpdateColor"].Fades ? SysVec3.One : r["UpdateColor"].Tint( 0, 0, C() ));
		// as large as the effect is put up, and as its place in it makes it
		float own = new SysVec3( r.Place.M21, r.Place.M22, r.Place.M23 ).Length(), big = p.Scale * own; var at = p.At + World( place, true ) * Metre * p.Scale;
		if ( r["SpawnPosition"].ByCamera && Scene.Camera is { } camera && camera.IsValid() ) at = camera.WorldPosition + camera.WorldRotation.Forward * (r["SpawnPosition"].Ahead * Metre) + new Vector3( place.Z, place.X, place.Y ) * Metre;
		float floor = float.MinValue; if ( r.Rests && Scene.Trace.Ray( at, at + Vector3.Down * 12 * Metre ).WithoutTags( "trigger", "player", "npc", "debris", "ragdoll" ).Run() is { Hit: true, StartedSolid: false } under ) floor = under.HitPosition.z + 0.4f;
		return new()
		{
			Floor = floor, At = at, Goes = World( way, false ) * (r.Speed * V( "SpawnSpeed" ) * Metre * p.Scale), Lives = r.Lives <= 0 && (p.Stands || r.Lasts <= 0) ? Forever : MathF.Max( r.Lives * (1 - r.LivesLess * C()), 0.02f ), Size = r.Size * V( "SpawnSize" ) * big, Turn = r["SpawnRotation"].IsPlace ? C() : r.Turned * V( "SpawnRotation" ), Turns = r.Turns * V( "SpawnRotationSpeed" ),
			Frame = MathF.Floor( r.FirstFrame * V( "SpawnAnimationFrame" ) ), Falls = r.Falls * (1 - r.FallsLess * C()), Colour = new( tint.X, tint.Y, tint.Z ), ChanceA = C(), ChanceB = C(), FlipU = C() < r.FlipU, FlipV = C() < r.FlipV, Axis = Vector3.Random.Normal,
			Shown = look.Model is null ? null : new SceneObject( Scene.SceneWorld, look.Model, new Transform( p.At ) )
		};
	}

	/// <summary>Its colour just now.</summary>
	static Color Now( FxRecipe r, in Particle q, float life, float speed = 0 ) { if ( !r["UpdateColor"].Fades ) return q.Colour; var by = r["UpdateColor"].Tint( life, speed, q.ChanceB ); return new( q.Colour.r * by.X, q.Colour.g * by.Y, q.Colour.b * by.Z ); }

	static void Show( Emitter e )
	{
		var r = e.Look.Recipe; foreach ( var q in e.All ) if ( q.Shown.IsValid() ) { float size = q.Size * r["UpdateSize"].At( q.Age / q.Lives, 0, q.ChanceA ); q.Shown.Transform = new( q.At, Rotation.FromAxis( q.Axis, q.Turn * 360 ), MathF.Max( size, 0.001f ) ); q.Shown.ColorTint = Now( r, q, q.Age / q.Lives ).WithAlpha( 1 ); q.Shown.Flags.CastShadows = false; }
	}

	/// <summary>Draws the flat ones, turned to whoever looks.</summary>
	internal sealed class Drawn : SceneCustomObject
	{
		readonly List<Emitter> emitters; readonly List<Vertex> corners = new(); readonly List<(float Far, Particle Q)> order = new();
		public Drawn( SceneWorld world, List<Emitter> all ) : base( world ) { emitters = all; Flags.CastShadows = false; Flags.IsOpaque = false; Flags.IsTranslucent = true; Grow(); }

		/// <summary>Its bounds go with the particles.</summary>
		public void Grow()
		{
			BBox? all = null; foreach ( var e in emitters ) if ( e.Look.Flat ) foreach ( var q in e.All ) { var b = BBox.FromPositionAndSize( q.At, (q.Size * 2 + 0.2f) * Metre ); all = all?.AddBBox( b ) ?? b; }
			foreach ( var e in emitters ) if ( e.Look.Recipe.Ribbon && e.Goes ) { var b = BBox.FromPositionAndSize( e.Now, 0.5f * Metre ); all = all?.AddBBox( b ) ?? b; }
			if ( all is { } a ) Bounds = a;
		}

		public override void RenderSceneObject()
		{
			var eye = Graphics.CameraPosition; var seen = Graphics.CameraRotation; lock ( corners )
				foreach ( var e in emitters )
				{
					if ( !e.Look.Flat ) continue; if ( e.Look.Recipe.Ribbon ) { corners.Clear(); lock ( e.All ) Ribbon( e, eye ); e.Look.Attributes.Set( "ParticleUnit", Unit ); if ( corners.Count > 0 ) Graphics.Draw( corners, corners.Count, e.Look.Material, e.Look.Attributes ); continue; } order.Clear(); corners.Clear(); lock ( e.All ) foreach ( var q in e.All ) order.Add( (Vector3.Dot( q.At - eye, seen.Forward ), q) ); if ( order.Count == 0 ) continue;
					order.Sort( ( a, b ) => b.Far.CompareTo( a.Far ) ); foreach ( var (_, q) in order ) Quad( e, q, eye, seen ); if ( corners.Count == 0 ) continue;
					if ( e.Look.Bends is not null && order.Count > 0 && order.Min( o => o.Far ) < 25 * Metre ) { Graphics.GrabFrameTexture( "ParticleBehind", e.Look.Bent ); Graphics.Draw( corners, corners.Count, e.Look.Bends, e.Look.Bent ); }
					if ( e.Look.Material is null ) continue; e.Look.Attributes.Set( "ParticleUnit", Unit ); Graphics.Draw( corners, corners.Count, e.Look.Material, e.Look.Attributes );
				}
		}

		readonly List<(Vector3 At, Vector3 Side, float Wide, Color32 Colour, Vector4 More, Vector4 Light, float U)> band = new();

		/// <summary>One picture after the other along it, turned about its own length to whoever looks.</summary>
		void Ribbon( Emitter e, Vector3 eye )
		{
			var r = e.Look.Recipe; int n = e.All.Count; if ( n == 0 ) return; band.Clear(); int all = n + (e.Goes ? 1 : 0); if ( all < 2 ) return;
			for ( int i = 0; i < all; i++ )
			{
				var q = e.All[Math.Min( i, n - 1 )]; if ( i == n ) { q.At = e.Now; q.Age = 0; } float life = q.Age / q.Lives; float V( string step, float chance ) => r[step].At( life, q.Goes.Length / Metre, chance );
				var ahead = i + 1 < n ? e.All[i + 1].At : i + 1 < all ? e.Now : q.At; var behind = i > 0 ? e.All[Math.Min( i - 1, n - 1 )].At : q.At; var side = (ahead - behind).Cross( eye - q.At ).Normal;
				float ends = MathF.Min( r.FadeOut > 0 ? i / r.FadeOut : 1, r.FadeIn > 0 ? (all - 1 - i) / r.FadeIn : 1 ), alpha = Math.Clamp( V( "UpdateTransparency", q.ChanceA ) * (r.Has( "UpdateTransparencySecondary" ) ? V( "UpdateTransparencySecondary", q.ChanceB ) : 1) * ends, 0, 1 ); var tint = Now( r, q, life ); float bright = MathF.Max( MathF.Max( tint.r, tint.g ), MathF.Max( tint.b, 1 ) );
				band.Add( (q.At, side, q.Size * V( "UpdateSize", q.ChanceA ) * Metre * 0.5f, new( Byte( tint.r / bright ), Byte( tint.g / bright ), Byte( tint.b / bright ), Byte( alpha ) ), new( 0, MathF.Max( r.Exponent * V( "UpdateAlphaLevelScale", q.ChanceB ), 0.01f ), r.AlphaMin * V( "UpdateAlphaLevelMin", q.ChanceB ), r.AlphaMax * V( "UpdateAlphaLevelMax", q.ChanceB ) ), new( r.Light * bright, r.Wrap, r.Emissive ? 1 + Math.Clamp( r.Steady, 0, 1 ) : 0, 0 ), i / r.PerPicture) );
			}
			float Folds( float u ) { if ( !r.Mirrored ) return u; u %= 2; return u > 1 ? 2 - u : u; }
			for ( int i = 0; i + 1 < all; i++ )
			{
				var (a, b) = (band[i], band[i + 1]); float from = r.Mirrored ? Folds( a.U ) : a.U % 1, to = r.Mirrored ? Folds( b.U ) : from + b.U - a.U;
				Vertex Corner( (Vector3 At, Vector3 Side, float Wide, Color32 Colour, Vector4 More, Vector4 Light, float U) at, float u, float v ) => new() { Position = at.At + at.Side * at.Wide * (v * 2 - 1), Color = at.Colour, Normal = (eye - at.At).Normal, TexCoord0 = new( u, v, u, v ), TexCoord1 = at.More, Tangent = at.Light };
				Vertex p = Corner( a, from, 0 ), q = Corner( b, to, 0 ), s = Corner( b, to, 1 ), t = Corner( a, from, 1 ); corners.Add( p ); corners.Add( q ); corners.Add( s ); corners.Add( p ); corners.Add( s ); corners.Add( t );
			}
		}

		void Quad( Emitter e, Particle q, Vector3 eye, Rotation seen )
		{
			var r = e.Look.Recipe; float life = q.Age / q.Lives, speed = q.Goes.Length / Metre, far = (q.At - eye).Length / Metre, near = r.NearOver > 0 ? Math.Clamp( (far - r.NearFrom) / r.NearOver, 0, 1 ) : Math.Clamp( (far - 0.2f) / 0.3f, 0, 1 ); if ( r.FarTo > 0 && r.FarOver > 0 ) near *= Math.Clamp( (r.FarTo - far) / r.FarOver, 0, 1 );
			// rain and dust about whoever looks: gone where that room ends
			if ( r.Room != default ) { var off = (q.At - eye - seen.Forward * (r.RoomAhead * Metre)) / Metre; float Edge( float by, float half, float over ) => Math.Clamp( (half - MathF.Abs( by )) / MathF.Max( over, 0.01f ), 0, 1 ); near *= Edge( off.y, r.Room.X, r.RoomFades.X ) * Edge( off.z, r.Room.Y, r.RoomFades.Y ) * Edge( off.x, r.Room.Z, r.RoomFades.Z ); }
			// Laid out as its emitter lies, which is how a street lamp has two cones standing crosswise; upright and turned to whoever looks, like the fog
			// between the houses; along the way it goes; or flat on the screen.
			bool laid = r.Alignment.EndsWith( "Emittable" ), upright = r.Alignment.EndsWith( "FixedRotation" ), along = r.Alignment.EndsWith( "Direction" ); var to = (eye - q.At).Normal; var run = q.Goes.Length > 0.01f ? q.Goes.Normal : e.Faces;
			float facing = laid ? MathF.Abs( Vector3.Dot( to, e.Ahead ) ) : upright ? to.WithZ( 0 ).Length : along ? MathF.Sqrt( MathF.Max( 1 - MathF.Pow( Vector3.Dot( to, run ), 2 ), 0 ) ) : 1, through = e.Through;
			float V( string step, float chance ) => r[step].At( life, speed, chance, facing, through );
			float alpha = Math.Clamp( V( "UpdateTransparency", q.ChanceA ) * (r.Has( "UpdateTransparencySecondary" ) ? V( "UpdateTransparencySecondary", q.ChanceB ) : 1), 0, 1 ) * near; if ( alpha <= 0.002f ) return; float grows = r.GrowsOver > 0 ? r.GrowsFrom + (r.GrowsTo - r.GrowsFrom) * Math.Clamp( far / r.GrowsOver, 0, 1 ) : 1, size = q.Size * V( "UpdateSize", q.ChanceA ) * Metre * 0.5f * grows, wide = size * V( "UpdateSizeX", q.ChanceA ), high = size * V( "UpdateSizeY", q.ChanceA );
			float turn = q.Turn * MathF.Tau, cos = MathF.Cos( turn ), sin = MathF.Sin( turn ); var (right, up) = (seen.Right * cos + seen.Up * sin, seen.Up * cos - seen.Right * sin); var drawn = Vector3.Zero;
			void Turned( Vector3 r1, Vector3 u1 ) => (right, up) = (r1 * cos + u1 * sin, u1 * cos - r1 * sin);
			if ( laid ) Turned( e.Aside, e.Upward ); else if ( upright ) Turned( to.Cross( Vector3.Up ).Normal, Vector3.Up ); else if ( along && !run.IsNearZeroLength ) Turned( run, run.Cross( to ).Normal ); else if ( r.Alignment.Contains( "MotionStretch" ) ) drawn = q.Goes.SubtractDirection( seen.Forward ) * (r.Stretch * Shutter * 0.5f);
			var tint = Now( r, q, life, speed ); float bright = MathF.Max( MathF.Max( tint.r, tint.g ), MathF.Max( tint.b, 1 ) ); var colour = new Color32( Byte( tint.r / bright ), Byte( tint.g / bright ), Byte( tint.b / bright ), Byte( alpha ) );
			float frame = q.Frame % r.Frames, part = frame - MathF.Floor( frame ); int first = (int)frame % r.Frames, next = (first + 1) % r.Frames; if ( r.FrameSpeed == 0 ) part = 0; int rows = (r.Frames + r.Columns - 1) / r.Columns;
			var more = new Vector4( part, MathF.Max( r.Exponent * V( "UpdateAlphaLevelScale", q.ChanceB ), 0.01f ), r.AlphaMin * V( "UpdateAlphaLevelMin", q.ChanceB ), r.AlphaMax * V( "UpdateAlphaLevelMax", q.ChanceB ) ); var light = new Vector4( r.Light * bright, r.Wrap, r.Emissive ? 1 + Math.Clamp( r.Steady, 0, 1 ) : 0, 1 / MathF.Max( MathF.Min( r.Soft * Metre, size * 0.8f ), 0.1f ) ); var middle = right * (-r.PivotX * wide) - up * (r.PivotY * high);      // the pivot is the point of the picture that stays where the particle is: of a light cone its tip
			Vertex Corner( float x, float y )
			{
				float u = q.FlipU ? 1 - x : x, v = q.FlipV ? 1 - y : y; var out1 = right * ((x * 2 - 1) * wide) + up * ((1 - y * 2) * high); var at = q.At + middle + out1; if ( !drawn.IsNearZeroLength ) at += drawn * MathF.Sign( Vector3.Dot( out1, drawn ) );
				return new Vertex { Position = at, Color = colour, Normal = (-seen.Forward + out1 / MathF.Max( size, 0.001f ) * 0.75f).Normal, TexCoord0 = new( (first % r.Columns + u) / r.Columns, (first / r.Columns + v) / rows, (next % r.Columns + u) / r.Columns, (next / r.Columns + v) / rows ), TexCoord1 = more, Tangent = light };
			}
			Vertex a = Corner( 0, 0 ), b = Corner( 1, 0 ), c = Corner( 1, 1 ), d = Corner( 0, 1 ); corners.Add( a ); corners.Add( b ); corners.Add( c ); corners.Add( a ); corners.Add( c ); corners.Add( d );
		}
		static byte Byte( float v ) => (byte)Math.Clamp( v * 255 + 0.5f, 0, 255 );
	}
}
