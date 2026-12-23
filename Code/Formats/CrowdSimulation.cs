using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// Moves the members of one <see cref="CrowdFlow"/> as Catalyst's boids do. How they do it was read in the game's code (2026-12-22;
/// the facts in C:/FrostbitePort/reference/crowds/BOIDS_FACTS.md) and is written here in the mount's own words. Frostbite space, metres;
/// nothing of the engine is used, so the probe can run it.
/// <list type="bullet">
/// <item>Five behaviours. People walk toward a point in their lane, turning at most their turning rate a second; near the camera those
/// ahead push them aside. Cars drive the same way but brake for the car ahead and stop at traffic signals. Naive and Drones fly straight
/// at the point (drones bob); Idle stand.</item>
/// <item>Each member has one speed for good: the range by a table of twelve, on its number. Its lane is a share of each node's radius
/// (SideOffsetRange and its steps), and at a corner it aims where its lane in meets its lane out.</item>
/// <item>From a node it goes on by weight, not back the way it came unless that is the only way. At the start they are spread evenly
/// over the network.</item>
/// </list>
/// Not read yet, and ours: when members that left come back (spawn nodes go by SpawnInterval and SpawnChance here), and what a member
/// does at a dead end (here: it leaves).
/// </summary>
public sealed class CrowdSimulation
{
	public sealed class Member
	{
		public Vector3 Position, Heading;
		public float Speed, Scale;
		public bool Present = true;                // not between leaving and coming back
		public bool Female;
		public int[] Look;                         // which blueprint of each part
		internal int Index, Prev = -1, Cur = -1, Next = -1;
		internal float Yaw;                        // degrees: 0 along +Z, 90 along +X
		internal float Side;                       // the lane, a share of each node's radius
		internal float Own;                        // its speed
		internal float Factor;                     // cars: how much of it, 0..1
		internal Vector3 Target;
		/// <summary>The node it is heading for and the one after (for the debug view).</summary>
		internal int To => Cur; internal int Then => Next;
		/// <summary>Cars: the one it braked for last (for the debug view and the probe).</summary>
		internal Member BrakedFor;
	}

	enum Kind { People, Cars, Idle, Naive, Drones }

	public readonly CrowdFlow Flow;
	public readonly Member[] Members;
	readonly Kind kind; readonly Random random;
	readonly List<Member>[] heading;               // members by the nearer of their two nodes
	readonly float[] nextSpawn; readonly Queue<Member> away = new();
	readonly int[][] incoming; readonly int[] green; readonly double[] change;   // traffic signals: the ways in, the one that may go, when that changes
	double time;

	/// <summary>Shares of the speed range, by a member's number (the game's table).</summary>
	static readonly float[] Paces = [0.2f, 0, 0.4f, 0.1f, 0.6f, 0.3f, 0.8f, 0.5f, 0.95f, 0.7f, 1, 0.85f];

	/// <param name="share">Of the members the flow asks for: its TargetSpawnedPercentage, or what the player makes of it.</param>
	public CrowdSimulation( CrowdFlow flow, int seed, float share = 1 )
	{
		Flow = flow; random = new Random( seed );
		kind = flow.Settings.Behaviour switch { "Cars" => Kind.Cars, "Idle" => Kind.Idle, "Naive" => Kind.Naive, "Drones" => Kind.Drones, _ => Kind.People };
		int count = flow.Nodes.Length;
		heading = new List<Member>[count]; for ( int i = 0; i < count; i++ ) heading[i] = new();
		nextSpawn = new float[count]; time = random.NextDouble() * 100;
		var into = Enumerable.Range( 0, count ).Select( _ => new List<int>() ).ToArray();
		for ( int i = 0; i < count; i++ ) foreach ( var (to, _) in flow.Nodes[i].Next ) if ( into[to].Count < 32 && !into[to].Contains( i ) ) into[to].Add( i );
		incoming = into.Select( l => l.ToArray() ).ToArray(); green = Enumerable.Repeat( -1, count ).ToArray(); change = new double[count];

		var ways = new List<(int From, int To, float Length)>(); float length = 0;
		for ( int i = 0; i < count; i++ ) foreach ( var (to, _) in flow.Nodes[i].Next ) { float l = Vector3.Distance( flow.Nodes[i].Position, flow.Nodes[to].Position ); ways.Add( (i, to, l) ); length += l; }
		Members = new Member[length > 0 || kind == Kind.Idle ? (int)MathF.Round( flow.Members * share ) : 0];
		for ( int i = 0; i < Members.Length; i++ )
		{
			var m = Members[i] = new Member { Index = i };
			m.Scale = Mix( flow.Scale.X, flow.Scale.Y );
			m.Female = random.NextDouble() >= flow.MaleProbability;
			var looks = m.Female ? flow.FemaleLooks : flow.Looks;
			m.Look = new int[looks.Count];
			for ( int s = 0; s < m.Look.Length; s++ ) m.Look[s] = Pick( looks[s].Length, k => looks[s][k].Weight );
		}

		// idle: one at each node when there are as many as nodes; otherwise, and for all others, spread evenly over the whole network
		if ( kind == Kind.Idle && Members.Length == count ) { for ( int i = 0; i < count; i++ ) StandAt( Members[i], i ); return; }
		if ( ways.Count == 0 ) { for ( int i = 0; i < Members.Length; i++ ) StandAt( Members[i], i % Math.Max( count, 1 ) ); return; }
		float gap = length / MathF.Max( Members.Length, 1 );
		var at = Enumerable.Range( 0, Members.Length ).Select( i => Math.Clamp( i * gap + Mix( 0, gap / 2 ), 0.5f, MathF.Max( 0.5f, length - 0.5f ) ) ).Order().ToArray();
		int w = 0; float passed = 0;
		for ( int i = 0; i < Members.Length; i++ )
		{
			while ( w < ways.Count - 1 && at[i] - passed > ways[w].Length ) { passed += ways[w].Length; w++; }
			Place( Members[i], ways[w].From, ways[w].To, at[i] - passed, ways[w].Length );
		}
	}

	float Mix( float a, float b ) => a + (b - a) * (float)random.NextDouble();

	int Pick( int count, Func<int, float> weight )
	{
		float sum = 0; for ( int i = 0; i < count; i++ ) sum += MathF.Max( 0, weight( i ) );
		if ( sum <= 0 ) return count - 1;
		float at = sum * (float)random.NextDouble();
		for ( int i = 0; i < count; i++ ) if ( (at -= MathF.Max( 0, weight( i ) )) <= 0 ) return i;
		return count - 1;
	}

	/// <summary>Where to go on from a node: the only way, or by weight one that does not lead straight back; none at a dead end.</summary>
	int After( int node, int from )
	{
		if ( node < 0 || Flow.Nodes[node].Next is not { Length: > 0 } next ) return -1;
		if ( next.Length == 1 ) return next[0].To;
		bool others = next.Any( n => n.To != from );
		return next[Pick( next.Length, i => others && next[i].To == from ? 0 : next[i].Weight )].To;
	}

	/// <summary>Its lane: by SideOffsetDiscreteSteps a share anywhere in the range, its low end, or the two ends turn about; then the jitter.</summary>
	float Lane( int index )
	{
		var s = Flow.Settings; float low = s.Side.X, high = s.Side.Y, lane;
		if ( s.SideSteps <= 0 ) lane = Mix( low, high );
		else if ( s.SideSteps == 1 ) lane = low;
		else if ( s.SideSteps == 2 ) lane = (index & 1) != 0 ? high : low;
		else { int k = random.Next( s.SideSteps ); lane = low + (high - low) * ((float)k / s.SideSteps - 1); }   // as the game has it (no crowd uses it)
		if ( MathF.Abs( s.SideJitter ) > 0 ) lane += (float)random.NextDouble() * s.SideJitter - s.SideJitter / 2;
		return lane;
	}

	float OwnSpeed( int index ) => Flow.Settings.Speed.X + (Flow.Settings.Speed.Y - Flow.Settings.Speed.X) * Paces[index % Paces.Length];

	/// <summary>The point it walks to: the node, or beside it in its lane, where the lane of the way in meets the lane of the way out.</summary>
	Vector3 TargetOf( Member m )
	{
		var node = Flow.Nodes[m.Cur]; float side = m.Side * node.Radius;
		if ( side == 0 || m.Prev < 0 ) return node.Position;
		var p = Flow.Nodes[m.Prev].Position; var c = node.Position;
		Vector2 Offset( Vector3 a, Vector3 b ) { float dx = b.X - a.X, dz = b.Z - a.Z, l = MathF.Sqrt( dx * dx + dz * dz ); return l > 1e-5f ? new Vector2( dz, -dx ) * (side / l) : Vector2.Zero; }
		var inOff = Offset( p, c ); var lone = new Vector3( c.X + inOff.X, c.Y, c.Z + inOff.Y );
		if ( m.Next < 0 || m.Next == m.Prev ) return lone;
		var n = Flow.Nodes[m.Next].Position; var outOff = Offset( c, n );
		// the line along the way in, moved into the lane, against the line along the way out
		var a1 = new Vector2( p.X, p.Z ) + inOff; var a2 = new Vector2( c.X, c.Z ) + inOff; var b1 = new Vector2( c.X, c.Z ) + outOff; var b2 = new Vector2( n.X, n.Z ) + outOff;
		var r = a2 - a1; var q = b2 - b1; float cross = r.X * q.Y - r.Y * q.X;
		if ( MathF.Abs( cross ) < 1e-6f ) return lone;
		var t = ((b1.X - a1.X) * q.Y - (b1.Y - a1.Y) * q.X) / cross; var hit = a1 + r * t;
		return new Vector3( hit.X, c.Y, hit.Y );
	}

	static float YawOf( Vector3 v ) => MathF.Atan2( v.X, v.Z ) * 180 / MathF.PI;
	static Vector3 Along( float yaw ) { var (sin, cos) = MathF.SinCos( yaw * MathF.PI / 180 ); return new Vector3( sin, 0, cos ); }

	/// <summary>Turn toward a heading, the short way, by at most so many degrees.</summary>
	static float Turn( float from, float to, float most )
	{
		float d = ((to - from) % 360 + 540) % 360 - 180;
		return MathF.Abs( d ) >= most ? from + MathF.CopySign( most, d ) : to;
	}

	void StandAt( Member m, int node )
	{
		var n = Flow.Nodes[node]; m.Prev = -1; m.Cur = node; m.Next = After( node, -1 ); m.Position = m.Target = n.Position;
		m.Yaw = n.Facing ?? (m.Next >= 0 ? YawOf( Flow.Nodes[m.Next].Position - n.Position ) : 0);   // facing: the node's (ours when it has none)
		m.Heading = Along( m.Yaw ); m.Speed = 0;
	}

	/// <summary>Set a member on a way, so far along it, in its lane, at its own speed.</summary>
	void Place( Member m, int from, int to, float along, float length )
	{
		m.Prev = from; m.Cur = to; m.Next = After( to, from ); m.Side = Lane( m.Index ); m.Own = OwnSpeed( m.Index ); m.Factor = 0;
		m.Target = TargetOf( m );
		var start = Flow.Nodes[from].Position; float f = length > 0 ? Math.Clamp( along / length, 0, 1 ) : 0;
		m.Position = start + (m.Target - start) * f;
		var way = m.Target - m.Position; m.Yaw = way.X * way.X + way.Z * way.Z > 1e-8f ? YawOf( way ) : YawOf( Flow.Nodes[to].Position - start );
		m.Heading = Along( m.Yaw ); m.Speed = kind == Kind.Idle ? 0 : m.Own;
	}

	/// <param name="eye">the camera, Frostbite space: those near it mind each other (AvoidanceSuppressDistance)</param>
	public void Step( float dt, Vector3? eye = null )
	{
		if ( kind == Kind.Idle || dt <= 0 ) return;
		time += dt;
		Spawn( dt );
		foreach ( var l in heading ) l.Clear();
		// each member is listed at the nearer of the node it comes from and the node it goes to (as the game lists them)
		foreach ( var m in Members ) if ( m.Present && m.Cur >= 0 ) heading[m.Prev >= 0 && Vector3.DistanceSquared( m.Position, Flow.Nodes[m.Prev].Position ) < Vector3.DistanceSquared( m.Position, Flow.Nodes[m.Cur].Position ) ? m.Prev : m.Cur].Add( m );
		if ( kind == Kind.Cars ) Signals();
		foreach ( var m in Members )
		{
			if ( !m.Present || m.Cur < 0 ) continue;
			switch ( kind )
			{
				case Kind.People: Walk( m, dt, eye ); break;
				case Kind.Cars: Drive( m, dt ); break;
				default: Fly( m, dt ); break;
			}
		}
	}

	/// <summary>On to the next node, or away: a node may take members out of the city (DespawnChance), and a dead end does (ours).</summary>
	bool Arrive( Member m )
	{
		var node = Flow.Nodes[m.Cur];
		if ( m.Next < 0 || (node.DespawnChance > 0 && random.NextDouble() < node.DespawnChance) ) { m.Present = false; away.Enqueue( m ); return false; }
		(m.Prev, m.Cur) = (m.Cur, m.Next); m.Next = After( m.Cur, m.Prev ); m.Target = TargetOf( m );
		return true;
	}

	/// <summary>Its height on the line from where it was to the point it goes to.</summary>
	static void OnSlope( Member m, Vector3 was )
	{
		var t = m.Target; if ( MathF.Abs( t.Y - was.Y ) <= 0.001f ) return;
		float dx = was.X - t.X, dz = was.Z - t.Z, l2 = dx * dx + dz * dz; if ( l2 == 0 ) return;
		float share = ((was.X - m.Position.X) * dx + (was.Z - m.Position.Z) * dz) / l2;
		m.Position.Y = was.Y + share * (t.Y - was.Y);
	}

	IEnumerable<Member> Near( Member m ) { if ( m.Prev >= 0 ) foreach ( var o in heading[m.Prev] ) yield return o; foreach ( var o in heading[m.Cur] ) yield return o; }

	void Walk( Member m, float dt, Vector3? eye )
	{
		var s = Flow.Settings; var node = Flow.Nodes[m.Cur];
		var to = m.Target - m.Position; float d = to.Length();
		if ( d < s.Radius + node.Radius ) { Arrive( m ); return; }
		var want = to / d;
		if ( s.Avoids && eye is { } e && Vector3.DistanceSquared( e, m.Position ) < s.SuppressDistance * s.SuppressDistance )
		{
			var face = Along( m.Yaw ); float near = s.Avoidance.X, far = s.Avoidance.Y, span = MathF.Max( far - near, 1e-4f );
			// those ahead push it aside, fully within the near distance and not at all from the far one
			foreach ( var o in Near( m ) )
			{
				if ( o == m || !o.Present ) continue;
				var apart = m.Position - o.Position; float d2 = apart.LengthSquared(); if ( d2 > far * far || d2 < 1e-8f ) continue;
				float dist = MathF.Sqrt( d2 ); apart /= dist;
				float push = 1 - Math.Clamp( (dist - near) / span, 0, 1 ), ahead = Math.Clamp( -Vector3.Dot( face, apart ), 0, 1 );
				want += apart * push * ahead;
			}
			// and what stands in the way at the two nodes (the weight as the game has it)
			foreach ( int k in new[] { m.Prev, m.Cur } )
			{
				if ( k < 0 ) continue;
				foreach ( var (at, radius) in Flow.Nodes[k].Obstacles )
				{
					var off = m.Position - at; float d2 = off.LengthSquared(); if ( d2 >= (far + radius) * (far + radius) ) continue;
					float gap = MathF.Max( 0, MathF.Sqrt( d2 ) - radius ); var way = off + face; if ( way.LengthSquared() < 1e-8f ) continue;
					want += Vector3.Normalize( way ) * (1 - (near - gap) / span);
				}
			}
			if ( want.LengthSquared() > 1 ) want = Vector3.Normalize( want );
		}
		var was = m.Position;
		m.Yaw = Turn( m.Yaw, YawOf( want ), s.TurningRate * dt );
		m.Heading = Along( m.Yaw ); m.Position += m.Heading * (m.Own * dt); m.Speed = m.Own;
		OnSlope( m, was );
	}

	/// <summary>Traffic signals: each round all ways in wait out the orange time, then one way in has green, the next one the round after.</summary>
	void Signals()
	{
		for ( int i = 0; i < Flow.Nodes.Length; i++ )
		{
			var n = Flow.Nodes[i]; if ( !n.Signal || time < change[i] ) continue;
			double round = n.Green + n.Orange; if ( round <= 0 ) { green[i] = -1; change[i] = double.MaxValue; continue; }
			long k = (long)Math.Floor( time / round ); double into = time - k * round;
			if ( into >= n.Orange ) { green[i] = incoming[i].Length > 0 ? incoming[i][k % incoming[i].Length] : -1; change[i] = (k + 1) * round; }
			else { green[i] = -1; change[i] = k * round + n.Orange; }
		}
	}

	/// <summary>Brake for a car ahead in its own lane, not one coming the other way: to a stop at the near distance, not at all from the far one.</summary>
	float Follow( Member m, Member o, float limit )
	{
		var s = Flow.Settings; var gap = o.Position - m.Position; float d2 = gap.LengthSquared(), far = s.Avoidance.Y, near = s.Avoidance.X;
		if ( d2 >= far * far ) return limit;
		var mine = Along( m.Yaw ); var its = Along( o.Yaw );
		if ( mine.X * its.X + mine.Z * its.Z < -0.35f ) return limit;
		var me2 = new Vector2( m.Position.X, m.Position.Z ); var it2 = new Vector2( o.Position.X, o.Position.Z ); var dir = new Vector2( mine.X, mine.Z );
		var a = me2 + dir * s.Radius; var b = me2 + dir * (far - s.Radius); var ab = b - a; float t = ab.LengthSquared() > 1e-8f ? Math.Clamp( Vector2.Dot( it2 - a, ab ) / ab.LengthSquared(), 0, 1 ) : 0;
		if ( Vector2.DistanceSquared( it2, a + ab * t ) > s.Radius * s.Radius ) return limit;
		// ahead of it: nearer than itself to the point between the two moved on by both headings
		var mid = (me2 + it2) * 0.5f + dir + new Vector2( its.X, its.Z ); if ( Vector2.DistanceSquared( mid, it2 ) + 1e-6f >= Vector2.DistanceSquared( mid, me2 ) ) return limit;
		return Math.Clamp( (MathF.Sqrt( d2 ) - near) / MathF.Max( far - near, 1e-4f ), 0, limit );
	}

	/// <summary>The turning rate near nodes with one of their own: theirs at the node, the crowd's from twice its radius out.</summary>
	float TurningRate( Member m, float toTarget )
	{
		float rate = Flow.Settings.TurningRate; if ( m.Prev < 0 ) return rate;
		var p = Flow.Nodes[m.Prev]; var c = Flow.Nodes[m.Cur]; float toPrev = Vector3.Distance( m.Position, p.Position );
		float Blend( CrowdNode n, float d ) { float r = Math.Clamp( (d - n.Radius) / MathF.Max( n.Radius, 1e-4f ), 0, 2 ) * 0.5f; return (1 - r) * n.TurningRate + r * rate; }
		if ( toPrev <= toTarget ) return p.TurningRate > 0 ? Blend( p, toPrev ) : rate;
		return c.TurningRate > 0 ? Blend( c, toTarget ) : rate;
	}

	void Drive( Member m, float dt )
	{
		var s = Flow.Settings; float limit = 1;
		for ( int guard = 0; guard < 4; guard++ )
		{
			var node = Flow.Nodes[m.Cur];
			// a signal that is not green for the way it comes in: from 2.5 to 0.75 times the node's radius out it slows, to stand at 1.25
			if ( node.Signal && m.Prev >= 0 && green[m.Cur] != m.Prev )
			{
				var way = node.Position - Flow.Nodes[m.Prev].Position; float len = MathF.Sqrt( way.X * way.X + way.Z * way.Z );
				if ( len > 1e-5f && node.Radius > 0 )
				{
					float r = MathF.Abs( ((m.Position.X - node.Position.X) * way.X + (m.Position.Z - node.Position.Z) * way.Z) / len ) / node.Radius;
					if ( r >= 0.75f && r <= 2.5f ) { limit = MathF.Max( 0, r - 1.25f ) * 0.8f; if ( limit <= 0 ) { m.Speed = 0; return; } break; }
				}
			}
			if ( Vector3.Distance( m.Target, m.Position ) >= node.Radius + s.Radius ) break;
			if ( !Arrive( m ) ) return;
		}
		// only crowds with AvoidanceEnabled brake for each other (the fast motorway, 400 cars, does not)
		m.BrakedFor = null;
		if ( s.Avoids ) foreach ( var o in Near( m ) ) { if ( o == m || !o.Present ) continue; float before = limit; limit = Follow( m, o, limit ); if ( limit < before ) m.BrakedFor = o; if ( limit <= 0 ) break; }
		m.Factor = MathF.Min( MathF.Max( MathF.Max( m.Factor - s.Deceleration * dt, 0 ), limit ), MathF.Min( m.Factor + s.Acceleration * dt, 1 ) );
		float toTarget = Vector3.Distance( m.Target, m.Position ), rate = TurningRate( m, toTarget );
		if ( rate * m.Factor > 0.1f ) m.Yaw = Turn( m.Yaw, YawOf( m.Target - m.Position ), rate * m.Factor * dt );
		var was = m.Position;
		m.Heading = Along( m.Yaw ); m.Speed = m.Own * m.Factor; m.Position += m.Heading * (m.Speed * dt);
		OnSlope( m, was );
	}

	/// <summary>Naive and Drones: straight at the point, up and down too, turning at most their rate; drones bob as they go.</summary>
	void Fly( Member m, float dt )
	{
		var s = Flow.Settings; var node = Flow.Nodes[m.Cur];
		if ( Vector3.Distance( m.Target, m.Position ) < s.Radius + node.Radius && !Arrive( m ) ) return;
		var to = m.Target - m.Position; float d = to.Length(); if ( d < 1e-5f ) return; var dir = to / d;
		float rate = kind == Kind.Drones ? TurningRate( m, d ) : s.TurningRate;
		m.Yaw = Turn( m.Yaw, YawOf( to ), rate * dt );
		float rise = dir.Y;
		if ( kind == Kind.Drones ) { float i = m.Index, t = (float)time; rise += 0.1f * (MathF.Sin( i * 0.35f + t * 2.1f ) + MathF.Sin( i * 0.65f + t * 4.3f ) + MathF.Sin( i * 1.65f + t )); }
		m.Heading = Along( m.Yaw ); m.Speed = m.Own;
		m.Position += new Vector3( m.Heading.X, rise, m.Heading.Z ) * (m.Own * dt);
	}

	/// <summary>Those who left come back at spawn nodes, every SpawnInterval seconds with SpawnChance (ours: the game's rule is not read).</summary>
	void Spawn( float dt )
	{
		if ( away.Count == 0 ) return;
		bool any = false;
		for ( int i = 0; i < nextSpawn.Length && away.Count > 0; i++ )
		{
			var n = Flow.Nodes[i];
			if ( n.SpawnInterval <= 0 || n.Next.Length == 0 ) continue;
			any = true;
			if ( (nextSpawn[i] -= dt) > 0 ) continue;
			nextSpawn[i] = n.SpawnInterval;
			if ( random.NextDouble() < n.SpawnChance ) SpawnAt( i );
		}
		if ( !any && Flow.Nodes.Length > 0 && Flow.Nodes[0].Next.Length > 0 ) SpawnAt( 0 );
	}

	/// <summary>At the start of one of the node's ways, by weight (as the game places one that comes back).</summary>
	void SpawnAt( int node )
	{
		var n = Flow.Nodes[node]; var m = away.Dequeue(); int to = n.Next[Pick( n.Next.Length, i => n.Next[i].Weight )].To;
		Place( m, node, to, 0, Vector3.Distance( n.Position, Flow.Nodes[to].Position ) ); m.Present = true;
	}
}
