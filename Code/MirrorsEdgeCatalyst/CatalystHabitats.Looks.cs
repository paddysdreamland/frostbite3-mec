using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Where the lair's characters look (ANT's Procedural Awareness 2, read in <see cref="NpcLooks"/>): at what NPC_LookAt_Entities names
/// (a character, 3 m to the left or right, the position an awareness target writes), while it lies inside the cone round the chest the
/// style gives, the head going the style's share of the way at its speed, the neck taking its shares of that from the bottom up, and the
/// eyes the rest as far as they turn; glancing at NPC_GlanceAt_Character and blinking at the style's rates. Ours: the exe's own sums are
/// not known, so the turn is shared out by slerp and smoothed by the head speed as a rate a second, the eyes follow at a quick fixed
/// rate, a glance takes head and eyes, a blink tick is 1/30 s, and a target position nobody has written is nothing to look at.
/// </summary>
public sealed partial class CatalystHabitats
{
	NpcLooks looks;
	const float EyeSpeed = 20, Tick = 1 / 30f;

	/// <summary>One character's look: its bones in every part of the outfit, how far it has turned, its glances and blinks.</summary>
	sealed class Gaze
	{
		public int Chest, Head;
		public Vector3 ChestAhead, ChestUp, HeadAhead, HeadUp;
		public readonly Dictionary<string, Vector3> EyeAhead = new();
		public readonly List<Part> Parts = new();
		public Rotation Turned = Rotation.Identity; public readonly Dictionary<string, Rotation> EyesTurned = new();
		public bool Tracking; public float NextGlance = -1, GlanceUntil = -1, NextBlink = -1, BlinkAt = -1, Close, Open; public (int Kind, int Who) Was = (-1, -1);

		/// <summary>One part's bones: under the lower neck but not the upper, under the upper neck but not the head, under the head; the eyes;
		/// the lids the blink moves, with their parents and the turn and shift a full blink gives them.</summary>
		public sealed class Part
		{
			public SkinnedModelRenderer Renderer; public int Neck = -1, UpperNeck = -1, Head = -1; public int[] Necks, Uppers, Heads; public (string Name, int Bone)[] Eyes;
			public (int Bone, int Parent, Rotation Turn, Vector3 Shift)[] Lids = [];
			/// <summary>The face bones a spoken line moves (by skeleton index), with this part's index for them and for their parents; parents first.</summary>
			public (int Skeleton, int Bone, int Parent)[] Face = [];
		}

		public static Gaze For( Person p, NpcLooks looks )
		{
			if ( looks is null || p.Skeleton is not { } s || !p.Body.IsValid() || p.Body.Model is not { } m ) return null;
			Rotation Rest( string bone ) => Array.IndexOf( s.Bones, bone ) is >= 0 and var i ? CatalystLevel.ToTransform( s.Model[i] ).Rotation : Rotation.Identity;
			var g = new Gaze { Chest = m.Bones.GetBone( "Spine2" )?.Index ?? -1, Head = m.Bones.GetBone( "Head" )?.Index ?? -1 };
			if ( g.Chest < 0 || g.Head < 0 ) return null;
			(g.ChestAhead, g.ChestUp, g.HeadAhead, g.HeadUp) = (Rest( "Spine2" ).Inverse * Vector3.Forward, Rest( "Spine2" ).Inverse * Vector3.Up, Rest( "Head" ).Inverse * Vector3.Forward, Rest( "Head" ).Inverse * Vector3.Up);
			foreach ( var eye in new[] { "LeftEye", "RightEye" } ) g.EyeAhead[eye] = Rest( eye ).Inverse * Vector3.Forward;
			// a full blink: the lid-closing muscles of its own face (LLidClose_13, RLidClose_14)
			var lids = new Dictionary<string, (Rotation Turn, Vector3 Shift)>();
			foreach ( int muscle in new[] { 12, 13 } )
			{
				if ( p.Face is not { } f || muscle >= f.Turns.Length ) break;
				foreach ( var (bone, q) in f.Turns[muscle] ) lids[bone] = (new Rotation( q.Z, q.X, q.Y, q.W ), lids.GetValueOrDefault( bone ).Shift);
				foreach ( var (bone, v) in f.Shifts[muscle] ) lids[bone] = (lids.TryGetValue( bone, out var had ) ? had.Turn : Rotation.Identity, MeshSetModelLoader.ToSbox( v ) * Metre);
			}
			foreach ( var r in p.Root.GetComponentsInChildren<SkinnedModelRenderer>() )
			{
				if ( r.Model is not { } pm ) continue;
				int B( string name ) => pm.Bones.GetBone( name )?.Index ?? -1;
				bool Under( BoneCollection.Bone bone, string top ) { for ( var up = bone; up is not null; up = up.Parent ) if ( up.Name == top ) return true; return false; }
				var all = pm.Bones.AllBones.ToList();
				var part = new Part
				{
					Renderer = r, Neck = B( "Neck" ), UpperNeck = B( "Neck1" ), Head = B( "Head" ),
					Necks = all.Where( b => Under( b, "Neck" ) && !Under( b, "Neck1" ) ).Select( b => b.Index ).ToArray(),
					Uppers = all.Where( b => Under( b, "Neck1" ) && !Under( b, "Head" ) ).Select( b => b.Index ).ToArray(),
					Heads = all.Where( b => Under( b, "Head" ) ).Select( b => b.Index ).ToArray(),
					Eyes = new[] { "LeftEye", "RightEye" }.Select( e => (e, B( e )) ).Where( e => e.Item2 >= 0 ).ToArray(),
					Lids = lids.Select( l => (B( l.Key ), pm.Bones.GetBone( l.Key )?.Parent?.Index ?? -1, l.Value.Turn, l.Value.Shift) ).Where( l => l.Item1 >= 0 && l.Item2 >= 0 ).ToArray(),
					Face = (p.Fit?.Bones ?? []).OrderBy( i => i ).Select( i => (i, B( s.Bones[i] ), s.Parents[i] >= 0 ? B( s.Bones[s.Parents[i]] ) : -1) ).Where( x => x.Item2 >= 0 && x.Item3 >= 0 ).ToArray(),
				};
				if ( part.Necks.Length + part.Uppers.Length + part.Heads.Length > 0 ) g.Parts.Add( part );
			}
			return g;
		}
	}

	/// <summary>Turns heads and eyes and closes lids, on top of what the animations do: the finished pose of every part is changed.</summary>
	protected override void OnPreRender()
	{
		PlaceProps();
		if ( looks is null ) return; float dt = Time.Delta; if ( dt <= 0 ) return;
		foreach ( var person in people ) if ( person.Body.IsValid() && person.Gaze is { } g ) Look( person, g, dt );
	}

	/// <summary>The head of a character of this sub-level by who it is (NPC_Character_Gamestate); the player is Faith or Player.</summary>
	Vector3? HeadOf( int who )
	{
		if ( who is 0 or 3 ) return Scene.GetAllComponents<PlayerController>().FirstOrDefault() is { } pc ? pc.EyePosition : null;
		foreach ( var h in Scene.GetAllComponents<CatalystHabitats>() )
			foreach ( var p in h.people )
				if ( looks is not null && p.State( looks.Who ) == who && p.Body.IsValid() && p.Gaze is { } g && p.Body.SceneModel is { } m && m.IsValid() ) return m.GetBoneWorldTransform( g.Head ).Position;
		return null;
	}

	void Look( Person person, Gaze g, float dt )
	{
		var shown = person.Body.SceneModel; if ( shown is null || !shown.IsValid() ) return;
		var style = looks.Styles.GetValueOrDefault( person.State( looks.Behavior ) ?? 0 ) ?? looks.Styles.GetValueOrDefault( 0 ); if ( style is null ) return;
		var head = shown.GetBoneWorldTransform( g.Head ); var chest = shown.GetBoneWorldTransform( g.Chest ); float now = Time.Now;

		// what it looks at (NPC_LookAt_Entities): nothing, a character, 3 m to its left or right, or the target position written for it
		int kind = person.State( looks.Entities ) ?? 0, who = person.State( looks.Character ) ?? 3;
		Vector3? target = kind switch
		{
			1 => HeadOf( who ),
			2 => head.Position + person.Root.WorldRotation * Vector3.Left * 3 * Metre,
			3 => head.Position + person.Root.WorldRotation * Vector3.Right * 3 * Metre,
			4 => HeldTarget( person ) ?? (person.Written.TryGetValue( looks.Target, out var w ) && w is SysVec3 v ? MeshSetModelLoader.ToSbox( v ) * Metre : null),
			_ => null,
		};
		// a new thing to look at: most styles blink then
		if ( (kind, who) != g.Was ) { if ( g.Was.Kind >= 0 && Random.Shared.NextSingle() < style.BlinkOnSwitch ) g.NextBlink = now; g.Was = (kind, who); }
		// now and then a glance at somebody else, for a moment
		if ( style.GlanceForMax > 0 && target is not null )
		{
			if ( g.NextGlance < 0 ) g.NextGlance = now + Between( style.GlanceEveryMin, style.GlanceEveryMax );
			if ( now >= g.NextGlance ) { g.GlanceUntil = now + Between( style.GlanceForMin, style.GlanceForMax ); g.NextGlance = g.GlanceUntil + Between( style.GlanceEveryMin, style.GlanceEveryMax ); }
			if ( now < g.GlanceUntil && HeadOf( person.State( looks.Glance ) ?? 3 ) is { } glance ) target = glance;
		}

		// inside the cone round its chest, and not too close: the head goes its share of the way
		var want = Rotation.Identity; bool tracking = false;
		if ( target is { } t )
		{
			var d = t - head.Position; var f = chest.Rotation * g.ChestAhead; var u = chest.Rotation * g.ChestUp; var l = Vector3.Cross( u, f ).Normal;
			float x = Vector3.Dot( d, f ), y = Vector3.Dot( d, l ), z = Vector3.Dot( d, u ), yaw = MathF.Atan2( y, x ), pitch = MathF.Atan2( z, MathF.Sqrt( x * x + y * y ) ), margin = g.Tracking ? style.Margin : 0;
			tracking = d.Length > style.Near * Metre && MathF.Abs( yaw ) <= style.Width / 2 + margin && MathF.Abs( pitch ) <= style.Height / 2 + margin;
			if ( tracking && !style.EyesOnly ) want = Rotation.Slerp( Rotation.Identity, Rotation.FromToRotation( head.Rotation * g.HeadAhead, d.Normal ), style.HeadShare );
		}
		g.Tracking = tracking;
		g.Turned = Rotation.Slerp( g.Turned, want, 1 - MathF.Exp( -style.HeadSpeed * dt ) );

		// the blink: closing, then opening again
		if ( g.NextBlink < 0 ) g.NextBlink = now + 1 / Between( style.BlinksMin, style.BlinksMax );
		if ( now >= g.NextBlink && g.BlinkAt < 0 ) { g.BlinkAt = now; g.Close = Between( style.CloseMin, style.CloseMax ) * Tick; g.Open = Between( style.OpenMin, style.OpenMax ) * Tick; g.NextBlink = now + 1 / Between( style.BlinksMin, style.BlinksMax ); }
		float shut = 0;
		if ( g.BlinkAt >= 0 ) { float since = now - g.BlinkAt; shut = since < g.Close ? since / g.Close : since < g.Close + g.Open ? 1 - (since - g.Close) / g.Open : 0; if ( since >= g.Close + g.Open ) g.BlinkAt = -1; }

		// a line being said: its face, from the clip that goes with it (muscles laid on the face bones as the model has them at rest)
		System.Numerics.Matrix4x4[] face = null;
		if ( person.Talking is { } talk && person.Fit is { } fit && person.Skeleton is { } skeleton )
		{
			float into = now - talk.Since;
			if ( talk.Take.FrameRate <= 0 || into > talk.Take.Muscles.Length / talk.Take.FrameRate ) person.Talking = null;
			else { face = new System.Numerics.Matrix4x4[skeleton.Bones.Length]; fit.Put( face, talk.Take.At( into, false ) ); }
		}
		bool turns = g.Turned.Angle() > 0.2f, eyes = tracking || g.EyesTurned.Count > 0;
		if ( !turns && !eyes && shut <= 0 && face is null ) return;
		// neck, upper neck and head share the turn from the bottom up
		float a = looks.NeckShare, b = (1 - a) * looks.UpperNeckShare, c = (1 - a - b) * looks.HeadShare;
		var turns3 = new[] { Rotation.Slerp( Rotation.Identity, g.Turned, a ), Rotation.Slerp( Rotation.Identity, g.Turned, b ), Rotation.Slerp( Rotation.Identity, g.Turned, c ) };
		foreach ( var part in g.Parts )
		{
			if ( !part.Renderer.IsValid() || part.Renderer.SceneModel is not { } m || !m.IsValid() ) continue;
			if ( !turns && part.Eyes.Length + part.Lids.Length == 0 && (face is null || part.Face.Length == 0) ) continue;
			// only what moves: with the head turned all that hangs on the neck, else the head, eyes and lids alone
			var pose = new Dictionary<int, Transform>();
			foreach ( int i in turns ? part.Necks.Concat( part.Uppers ).Concat( part.Heads ) : part.Eyes.Select( e => e.Bone ).Concat( part.Lids.SelectMany( l => new[] { l.Bone, l.Parent } ) ).Concat( face is null ? [] : part.Face.SelectMany( x => new[] { x.Bone, x.Parent } ) ).Append( part.Head ) ) if ( i >= 0 && !pose.ContainsKey( i ) ) pose[i] = m.GetBoneWorldTransform( i );
			var moved = new HashSet<int>();
			void Turn( IEnumerable<int> bones, int pivot, Rotation r ) { if ( pivot < 0 || !pose.TryGetValue( pivot, out var at ) ) return; var o = at.Position; foreach ( int i in bones ) { var x = pose[i]; pose[i] = x with { Position = o + r * (x.Position - o), Rotation = r * x.Rotation }; } }
			if ( turns )
			{
				Turn( part.Necks.Concat( part.Uppers ).Concat( part.Heads ), part.Neck, turns3[0] );
				Turn( part.Uppers.Concat( part.Heads ), part.UpperNeck, turns3[1] );
				Turn( part.Heads, part.Head, turns3[2] );
			}
			// the spoken face: every face bone where its parent now is, as the line's muscles put it
			if ( face is not null )
				foreach ( var (index, bone, parent) in part.Face )
				{
					var up = pose.TryGetValue( parent, out var known ) ? known : pose[parent] = m.GetBoneWorldTransform( parent );
					pose[bone] = up.WithScale( 1 ).ToWorld( CatalystLevel.ToTransform( face[index] ).WithScale( 1 ) ); moved.Add( bone );
				}
			// the eyes on the target, as far as they turn in the head
			if ( part.Head >= 0 && pose.TryGetValue( part.Head, out var h ) )
				foreach ( var (name, eye) in part.Eyes )
				{
					if ( !pose.TryGetValue( eye, out var e ) || !g.EyeAhead.TryGetValue( name, out var ahead ) ) continue;
					var aim = Rotation.Identity;
					if ( tracking && target is { } t2 )
					{
						var d = t2 - e.Position; var f = h.Rotation * g.HeadAhead; var u = h.Rotation * g.HeadUp; var l = Vector3.Cross( u, f ).Normal;
						float x = Vector3.Dot( d, f ), y = Vector3.Dot( d, l ), z = Vector3.Dot( d, u );
						float yaw = Math.Clamp( MathF.Atan2( y, x ), -looks.EyesSide, looks.EyesSide ), pitch = Math.Clamp( MathF.Atan2( z, MathF.Sqrt( x * x + y * y ) ), -looks.EyesDown, looks.EyesUp );
						var dir = f * MathF.Cos( pitch ) * MathF.Cos( yaw ) + l * MathF.Cos( pitch ) * MathF.Sin( yaw ) + u * MathF.Sin( pitch );
						aim = Rotation.FromToRotation( e.Rotation * ahead, dir );
					}
					var had = g.EyesTurned.GetValueOrDefault( name, Rotation.Identity ); var now2 = Rotation.Slerp( had, aim, 1 - MathF.Exp( -EyeSpeed * dt ) );
					if ( !tracking && now2.Angle() < 0.2f ) g.EyesTurned.Remove( name ); else g.EyesTurned[name] = now2;
					pose[eye] = e with { Rotation = now2 * e.Rotation }; moved.Add( eye );
				}
			// the lids
			if ( shut > 0 )
				foreach ( var (bone, parent, turn, shift) in part.Lids )
				{
					var x = pose.TryGetValue( bone, out var known ) ? known : m.GetBoneWorldTransform( bone ); var up = pose.TryGetValue( parent, out var pk ) ? pk : m.GetBoneWorldTransform( parent );
					pose[bone] = x with { Position = x.Position + up.Rotation * (shift * shut), Rotation = x.Rotation * Rotation.Slerp( Rotation.Identity, turn, shut ) }; moved.Add( bone );
				}
			foreach ( var (i, x) in pose ) if ( turns || moved.Contains( i ) ) m.SetBoneWorldTransform( i, x );
		}
	}

	static float Between( float low, float high ) => low + Random.Shared.NextSingle() * MathF.Max( 0, high - low );
}
