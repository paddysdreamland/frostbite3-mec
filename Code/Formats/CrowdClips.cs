using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>An animation as a crowd plays it, ready for one skeleton.</summary>
public sealed class CrowdClip
{
	public string Name;
	public Guid Controller;                 // what crowds call it: the AntRef in a SwarmBlueprint
	public float FrameRate;
	/// <summary>How fast the ground goes by under it, metres a second; 0 for one that stands.</summary>
	public float Speed;
	/// <summary>Where the body is on average, on the ground, and which way it looks: many clips are one half of a scene for two, away from their own middle.</summary>
	public Vector3 Middle, Facing = Vector3.UnitZ;
	/// <summary>Bones relative to their parents, on the spot: the way travelled is the crowd's business.</summary>
	public Matrix4x4[][] Frames;
}

/// <summary>
/// The animations Catalyst's crowds play. A SwarmBlueprint names, for its men and its women, an ANT controller and a master
/// skeleton; the clip is in the level's ANT package. Whatever mesh hangs on that skeleton can play it.
/// </summary>
public sealed class CrowdClips
{
	readonly Dictionary<string, List<CrowdClip>> bySkeleton = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>What a swarm's men and women play: the controller and the skeleton asset's name.</summary>
	public static IEnumerable<(Guid Controller, string Skeleton)> PlayedBy( FrostbiteFileSystem fs, EbxPartition swarm )
	{
		foreach ( var o in swarm.Objects.Where( o => o.Type == "AntAnimatableEntityData" ) )
		{
			if ( o["AnimationData"] is not EbxObject data || data["RootController"] is not EbxObject controller || data["Animatable"] is not EbxObject body ) continue;
			if ( controller["AssetGuid"] is Guid id && body["MasterSkeletonAsset"] is EbxPointer m && fs.ReadEbx( m.FileGuid )?.Root?["MasterSkeleton"] is EbxPointer s && fs.EbxByGuid.TryGetValue( s.FileGuid, out var skeleton ) )
				yield return (id, skeleton);
		}
	}

	public CrowdClips( FrostbiteFileSystem fs, Skeletons skeletons )
	{
		var folder = fs.Profile.CrowdFolder; if ( folder is null ) return;   // where the game keeps a level's swarms (GameProfile)
		foreach ( var level in fs.EbxRootType.Where( x => x.Value == "SwarmBlueprint" && x.Key.Contains( folder ) ).GroupBy( x => x.Key[..x.Key.IndexOf( folder )] ) )
		{
			var wanted = level.SelectMany( x => fs.ReadEbx( x.Key ) is { } swarm ? PlayedBy( fs, swarm ) : [] ).Distinct().ToList();
			if ( wanted.Count == 0 || !fs.Res.TryGetValue( $"animations/antanimations/{level.Key}/{level.Key[(level.Key.LastIndexOf( '/' ) + 1)..]}_win32_antstate", out var res ) ) continue;
			var package = new AntPackage( fs.Read( res ) );         // 295 MB for the city: only ever held in here
			foreach ( var (controller, name) in wanted )
			{
				if ( skeletons.All.FirstOrDefault( s => s.Name == name ) is not { } skeleton ) continue;
				var rig = fs.Profile.CrowdRig( name );
				Add( AntClip.Read( package, package.Export( controller ), rig ), controller, skeleton );
			}
			foreach ( var (clip, rig, name) in fs.Profile.CrowdStanding )
				if ( skeletons.All.FirstOrDefault( s => s.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) is { } skeleton ) Add( AntClip.Read( package, clip, rig ), default, skeleton );
		}
	}

	void Add( AntClip clip, Guid controller, Skeleton skeleton )
	{
		if ( clip is null ) return;
		if ( !bySkeleton.TryGetValue( skeleton.Name, out var all ) ) bySkeleton[skeleton.Name] = all = new();
		if ( all.All( c => c.Name != clip.Name ) ) all.Add( Make( clip, controller, skeleton ) );
	}

	public IReadOnlyList<CrowdClip> For( Skeleton skeleton ) => skeleton is not null && bySkeleton.TryGetValue( skeleton.Name, out var all ) ? all : Array.Empty<CrowdClip>();
	public CrowdClip Find( Guid controller, string skeleton ) => skeleton is not null && bySkeleton.TryGetValue( skeleton, out var all ) ? all.FirstOrDefault( c => c.Controller == controller ) : null;

	public CrowdClip Find( string name ) => bySkeleton.Values.SelectMany( x => x ).FirstOrDefault( c => c.Name == name );

	static CrowdClip Make( AntClip clip, Guid controller, Skeleton s )
	{
		int hip = Array.IndexOf( s.Bones, "Hips" ), legL = Array.IndexOf( s.Bones, "LeftUpLeg" ), legR = Array.IndexOf( s.Bones, "RightUpLeg" ); Vector3 middle = default, across = default;
		int root = Array.IndexOf( s.Bones, "AITrajectory" ), left = Array.IndexOf( s.Bones, "LeftFoot" ), right = Array.IndexOf( s.Bones, "RightFoot" );
		var poses = new Matrix4x4[clip.Frames][]; var way = new List<float>(); var slide = new List<float>(); float lastRoot = 0; Vector3 lastLeft = default, lastRight = default; float low = float.MaxValue;
		for ( int f = 0; f < poses.Length; f++ )
		{
			var pose = poses[f] = clip.Pose( s, f );
			float at = root < 0 ? 0 : pose[root].Translation.Z;
			if ( root >= 0 ) pose[root].Translation = s.Local[root].Translation;       // only that: the clip turns this bone another way than the skeleton does
			if ( left < 0 || right < 0 ) continue;
			var model = s.ToModel( pose ); if ( hip >= 0 && legL >= 0 && legR >= 0 ) { middle += model[hip].Translation / poses.Length; across += model[legR].Translation - model[legL].Translation; }
			var l = model[left].Translation; var r = model[right].Translation; low = MathF.Min( low, MathF.Min( l.Y, r.Y ) );
			if ( f > 0 )
			{
				if ( MathF.Abs( at - lastRoot ) < 0.5f ) way.Add( at - lastRoot );     // a loop may jump back inside the clip
				slide.Add( l.Y + lastLeft.Y < r.Y + lastRight.Y ? lastLeft.Z - l.Z : lastRight.Z - r.Z );
			}
			(lastRoot, lastLeft, lastRight) = (at, l, r);
		}
		// some clips travel, some walk on the spot: then the foot on the ground tells how fast it slides back under the body
		float speed = way.Count > 0 ? way.Average() * clip.FrameRate : 0;
		if ( speed < 0.1f && slide.Count > 0 ) { slide.Sort(); speed = slide[slide.Count / 2] * clip.FrameRate; }
		// the crowd's enforcer has shorter legs than the one his walk was made for, and would float four centimetres (ours)
		int hips = Array.IndexOf( s.Bones, "Hips" ); float floats = left < 0 ? 0 : low - s.Model[left].Translation.Y;
		if ( hips >= 0 && floats is > 0.02f and < 0.2f ) foreach ( var pose in poses ) pose[hips].Translation -= Vector3.UnitY * floats;
		// the long ones are people standing about: half the frames will do
		int step = poses.Length > 300 ? 2 : 1;
		across.Y = 0; middle.Y = 0;
		return new() { Name = clip.Name, Controller = controller, Middle = middle, Facing = across.LengthSquared() > 1e-6f ? Vector3.Normalize( Vector3.Cross( Vector3.UnitY, across ) ) : Vector3.UnitZ, FrameRate = clip.FrameRate / step, Speed = speed < 0.1f ? 0 : speed, Frames = poses.Where( ( _, i ) => i % step == 0 ).ToArray() };
	}
}
