using System.Numerics; using Frostbite3.Formats; using Frostbite3.MirrorsEdgeCatalyst.Data;
static class CrowdTest
{
	public static void Run( FrostbiteFileSystem fs, float seconds, bool people )
	{
		fs.BuildGuidIndex(); var sw = System.Diagnostics.Stopwatch.StartNew(); var flows = Crowds.Read( fs, "levels/sp/sp_maincity/sp_maincity" );
		Console.WriteLine( $"read in {sw.ElapsedMilliseconds} ms: {flows.Count} flows, {flows.Count( f => f.Vehicles )} of vehicles with {flows.Where( f => f.Vehicles ).Sum( f => f.Members )} members; looks missing in {flows.Count( f => f.Looks.Count == 0 )}" );
		double stepMs = 0; long steps = 0; int id = 0;
		foreach ( var f in flows.Where( f => f.Vehicles != people ) )
		{
			id++; if ( people && id % 12 != 0 ) continue;
			var sim = new CrowdSimulation( f, id ); float dt = 1 / 30f; int n = (int)(seconds / dt); double speed = 0, off = 0, worstOff = 0; long count = 0, still = 0, overlap = 0, pairs = 0; var jumps = 0; var last = sim.Members.Select( m => m.Position ).ToArray(); var was = sim.Members.Select( m => m.Present ).ToArray(); var visited = new HashSet<(int, int)>(); var stuck = new float[sim.Members.Length]; float longest = 0; double present = 0;
			var segs = new List<(Vector3 A, Vector3 B, float R)>(); for ( int i = 0; i < f.Nodes.Length; i++ ) foreach ( var (t, _) in f.Nodes[i].Next ) segs.Add( (f.Nodes[i].Position, f.Nodes[t].Position, MathF.Max( f.Nodes[i].Radius, f.Nodes[t].Radius )) );
			for ( int s = 0; s < n; s++ )
			{
				sw.Restart(); sim.Step( dt ); stepMs += sw.Elapsed.TotalMilliseconds; steps++;
				for ( int i = 0; i < sim.Members.Length; i++ )
				{
					var m = sim.Members[i]; if ( m.Present && was[i] && Vector3.Distance( m.Position, last[i] ) > f.Settings.Speed.Y * dt * 1.5f + 0.01f ) jumps++; last[i] = m.Position; was[i] = m.Present;
					if ( !m.Present ) continue; stuck[i] = m.Speed < 0.05f ? stuck[i] + dt : 0; longest = MathF.Max( longest, stuck[i] );
				}
				if ( s % 30 != 0 ) continue;
				present += sim.Members.Count( m => m.Present );
				for ( int i = 0; i < sim.Members.Length; i++ )
				{
					var m = sim.Members[i]; if ( !m.Present ) continue; count++; speed += m.Speed; if ( m.Speed < 0.05f ) still++;
					if ( s % 300 == 0 ) { float d = float.MaxValue; foreach ( var (a, b, r) in segs ) { var ab = b - a; float t = Math.Clamp( Vector3.Dot( m.Position - a, ab ) / MathF.Max( ab.LengthSquared(), 1e-6f ), 0, 1 ); d = MathF.Min( d, Vector3.Distance( m.Position, a + ab * t ) - r ); } off += Math.Max( 0, d ); worstOff = Math.Max( worstOff, d ); for ( int j = i + 1; j < sim.Members.Length; j++ ) { var o = sim.Members[j]; if ( !o.Present ) continue; pairs++; if ( Vector3.Distance( o.Position, m.Position ) < f.Settings.Radius * 1.5f ) overlap++; } }
				}
			}
			Console.WriteLine( $"{f.Crowd,-22} {f.Settings.Behaviour,-11} {f.Members,3} members, {present / (n / 30.0),5:0} present; speed {speed / Math.Max( 1, count ):0.0} of {f.Settings.Speed.X:0.#}-{f.Settings.Speed.Y:0.#}; standing {100.0 * still / Math.Max( 1, count ):0.0}%, longest {longest:0} s; off the road by at most {worstOff:0.0} m; touching {1000.0 * overlap / Math.Max( 1, count / 10 ):0} per 1000 members; jumps {jumps}" );
		}
		Console.WriteLine( $"one step of a flow takes {stepMs / steps * 1000:0} us on average" );
	}
}
