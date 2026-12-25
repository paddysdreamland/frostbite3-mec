using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Faith's vault, from the game's code and data (traced 2026-12-20 from the user's dump; FAITH_MAP 2f: the ledge top 0x142f46120, the
// behind check 0x142edf630 / 0x142f258a0 / 0x142f14cb0, AllowedToVault in kernel a0350800, the Vault node, MovementSystem.VaultDatabase,
// the VaultDriver 0x142f10b60 / 0x142ee46f0). Our own code after those rules; what is not the game's is said where it is (GAPS.md).
public sealed partial class CatalystFaithMode
{
	/// <summary>What the ledge-top and behind checks found (MovementSystem.Obstacle.* beyond the forward probe).</summary>
	struct Behind
	{
		public bool CanVault, CanStand, CanStandBehind, CanHang;
		public Vector3 Top, Max, Min, Across;
		public float Height, Distance, BehindHeight, BehindLength, Real, Predicted, LandDistance;
	}
	Behind behind;

	/// <summary>The vault playing is the HangHeaveUp node's (its own ways out), not the Vault node's.</summary>
	bool vaultHeave;
	FaithSequence vault; float vaultTick, vaultYaw, vaultPre = 1, vaultPost = 1, vaultEndSpeed; bool vaultPostSet; Vector3 vaultJ0, vaultL, vaultE, vaultB; string vaultNote = "-"; readonly Random vaultRandom = new();

	/// <summary>
	/// The ledge top (the refine 0x142f4c7e0 + 0x142f46120, read 2026-12-20): a box swept straight down, centred 0.08 m behind the face (along
	/// its flattened normal), from the top of the free band to the bottom of the band that hit. The box (0x142f1b5d0, cached at character
	/// +0x1138) is 0.24 along the edge, 0.02 high and 0.08 deep, turned by the analyzer's frame (its -forward and up): so it reaches 0.04 to
	/// 0.12 m behind the face and finds the top of a rail thinner than 0.08 m, where a ray would pass behind it. A top within 45 deg of flat
	/// makes the ledge (its height the top's), within 30 deg one she can hang from. Else no ledge. The frame: the face's own (the analyzer's
	/// forward for a ledge met head on; INFERRED for others, GAPS.md).
	/// </summary>
	bool LedgeTop( ref Obstacle o, Vector3 feet, float gapLo, float gapHi, out bool canHang, out Vector3 topNormal )
	{
		canHang = false; topNormal = Vector3.Up;
		var flatN = o.Normal.WithZ( 0 ); flatN = flatN.Length > 1e-4f ? flatN.Normal : Vector3.Forward;
		var at = o.Position - flatN * 0.08f * Metre;
		var from = at.WithZ( feet.z + (gapHi + 0.01f) * Metre ); var to = at.WithZ( feet.z + (gapLo - 0.01f) * Metre );
		var frame = Rotation.LookAt( -flatN, Vector3.Up );
		var box = new BBox( new Vector3( -0.04f, -0.12f, -0.01f ) * Metre, new Vector3( 0.04f, 0.12f, 0.01f ) * Metre );
		var tr = Scene.Trace.Box( box, from, to ).Rotated( frame ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		if ( !tr.Hit || tr.StartedSolid || tr.Normal.z <= 0.707f ) return false;
		// the place: the face point's (x, z) with the top's height (the box's bottom where it stopped). From the user's FaithInsideCorner dump
		// (2026-12-21): every ledge point the game kept (FoundLedge Position of the hang ledge and of the inside-corner ledge, Faith's ledge list)
		// lies ON its face's plane to 0.1 mm at the top's height - not 0.08 m behind it, as 0x142f46120 had been read ("the probe line's (x, z)")
		o.Position = o.Position.WithZ( tr.EndPosition.z - 0.01f * Metre ); o.Height = (o.Position.z - feet.z) / Metre; topNormal = tr.Normal; canHang = tr.Normal.z > 0.866f;
		return true;
	}

	/// <summary>
	/// The behind check (0x142edf630, 0x142f258a0, 0x142f14cb0) for a ledge whose top was found: across the top along her trace direction
	/// (its part along the top's normal removed), from 0.46 m over and 0.46 m short of the ledge: the air over the front clear (a 0.15 m
	/// column from 0.32 m over her feet), the run across the top clear past 0.48 m, the floor behind by a 1.78 m trace down, and room to stand
	/// (0.84 m) on the top and behind. A vault ledge when it passes.
	/// </summary>
	Behind BehindCheck( Obstacle o, Vector3 topNormal, bool canHang, Rotation trace, Vector3 feet, Vector3 velocity, float floorZ )
	{
		var b = new Behind { Top = o.Position, Height = o.Height, Distance = o.Distance, CanHang = canHang };
		var fwd = trace.Forward; var d = (fwd - topNormal * Vector3.Dot( fwd, topNormal )).Normal; b.Across = d;
		var start = o.Position + Vector3.Up * 0.46f * Metre - d * 0.46f * Metre;
		SceneTrace Ball( float r, Vector3 a, Vector3 z ) => Scene.Trace.Sphere( r * Metre, a, z ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" );
		// A: the column over the ledge's front
		var a = Ball( 0.15f, start.WithZ( feet.z + 0.32f * Metre ), start + Vector3.Up * 0.32f * Metre ).Run(); if ( a.Hit || a.StartedSolid ) return b;
		// B: across the top. Its length: 0.46 + the behind trace length (BehindMin/MaxTraceLength 0.8..2.4 scaled by speed / 7): our reading of
		// the setup's [2] (not confirmed)
		float speed = new Vector2( velocity.x, velocity.y ).Length; float behindLength = Math.Clamp( speed / 7 * 2.4f, 0.8f, 2.4f ); b.LandDistance = behindLength;
		float length = 0.46f + behindLength; var bFrom = start + Vector3.Up * 0.32f * Metre;
		var across = Ball( 0.3f, bFrom, bFrom + d * length * Metre ).Run(); if ( across.StartedSolid ) return b;
		float run = across.Hit ? across.Distance / Metre : length; if ( across.Hit && run <= 0.48f ) return b; run -= 0.02f;
		// the floor behind: down 1.78 m from the far end of the clear run
		var far = start + d * run * Metre + Vector3.Up * 0.32f * Metre;
		var down = Ball( 0.3f, far, far + Vector3.Down * 1.78f * Metre ).Run();
		var floor = (down.Hit ? down.EndPosition : far + Vector3.Down * 1.78f * Metre) + Vector3.Down * 0.3f * Metre; b.Max = floor;
		// room to stand behind and on top (0.84 m up)
		var q3 = Ball( 0.3f, floor + Vector3.Up * 0.78f * Metre, floor + Vector3.Up * (0.78f + 0.84f) * Metre ).Run(); b.CanStandBehind = !q3.Hit && !q3.StartedSolid;
		var top = o.Position + Vector3.Up * (0.14f + 0.48f + 0.3f) * Metre;
		var q4 = Ball( 0.3f, top, top + Vector3.Up * 0.84f * Metre ).Run(); b.CanStand = !q4.Hit && !q4.StartedSolid;
		// no vault where the room behind is under 1 m high: the floor trace's hit and where the stand-up query behind hit, less than 1 m apart
		// (0x142f14cb0, read 2026-12-22: |floor hit y - query +0x2a0 hit y| < 1). A room of 1 m or more is a vault ledge even with no room to
		// stand: a vent's lip - she vaults or heaves in and crouches (the Vault and HangHeaveUp nodes' Crouch ways)
		if ( down.Hit && (q3.StartedSolid || q3.Hit && MathF.Abs( down.HitPosition.z - q3.HitPosition.z ) / Metre < 1) ) return b;
		// back along the top from over the floor behind (0.48 m up if she can stand there, else 0.9 m) to where the obstacle ends
		var backFrom = floor + Vector3.Up * ((b.CanStandBehind ? 0.48f : 0.9f) + 0.3f) * Metre;
		var back = Ball( 0.3f, backFrom, backFrom - d * MathF.Max( 0, run - 0.5f ) * Metre ).Run();
		b.Min = back.Hit && !back.StartedSolid ? floor - d * MathF.Max( 0, back.Distance / Metre - 0.02f ) * Metre : floor;
		b.BehindLength = new Vector2( o.Position.x - b.Min.x, o.Position.y - b.Min.y ).Length / Metre;
		b.BehindHeight = MathF.Max( 0, (o.Position.z - b.Min.z) / Metre );
		b.Real = (o.Position.z - floorZ) / Metre;
		// PredictedObstacleHeight (0x142f41a00): the hit over where her arc will be when she gets there
		float flat = new Vector2( velocity.x, velocity.y ).Length;
		if ( flat > 1.5e-5f ) { float t = o.Distance / flat; b.Predicted = (o.Position.z - (feet.z + (velocity.z * t - 0.5f * 19.64f * t * t) * Metre)) / Metre; }
		else b.Predicted = float.MaxValue;
		b.CanVault = true;
		return b;
	}

	/// <summary>MovementSystem.AllowedToVault (kernel a0350800).</summary>
	bool VaultAllowed( float fallingSpeed, float speed )
	{
		var b = behind; if ( !b.CanVault ) return false;
		bool notHangInstead = b.Predicted < 1 || fallingSpeed > 0 || !b.CanHang;
		bool near = b.Distance < 0.5f * (0.4f * b.Height) + 0.8f + 0.6f * (speed / 7.2f);
		return notHangInstead && near && b.Predicted > 0.1f;
	}

	/// <summary>
	/// The Vault node's entry: W held (Input.LeftStickForward), looking along her trajectory (Character.AimForward: within 45 deg; her body
	/// follows the look outside sequences), AllowedToVault, not from more than 10 m up (DeathLandingHeight) nor from more than 4 m over the
	/// obstacle (CantVaultLandingHeight).
	/// </summary>
	bool VaultEntry( Vector3 here, float fallingSpeed, float speed )
	{
		if ( held.Move.x <= 0.5f || obstacle.Type != ObstacleLedge && obstacle.Type != 6 ) return false;
		if ( (jumpStartZ - here.z) / Metre > 10 && airborne ) return false;
		if ( airborne && (jumpStartZ - behind.Top.z) / Metre > 4 ) return false;
		return VaultAllowed( fallingSpeed, speed );
	}

	/// <summary>The analysis with the ledge top and the behind check, for the vault (on her floor and in the air).</summary>
	void AnalyzeForVault( Vector3 here, Vector3 velocity, float magnitude, float stickAngle )
	{
		obstacle = Analyze( here, Controller.EyeAngles.yaw, velocity, magnitude, stickAngle ); behind = default;
		// MovementSystem.CanWallrunOnSurface: not on barbed wire, nor on a thing or in a volume that forbids it
		int excluded = obstacle.Type > ObstacleNone ? PamMovementExclusionEntity.At( Scene, obstacle.Position ) : 0;
		canWallrun = !obstacle.Barbed && (obstacle.Cant & TraversalFlags.Wallrun) == 0 && (excluded & PamMovementExclusionEntity.Wallrun) == 0;
		if ( obstacle.Type != ObstacleLedge ) return;
		var o = obstacle;
		// a free-climb line is its own ledge (0x142f12190 runs the behind / hang checks on it, not the ledge top)
		bool canHang = true; var topNormal = Vector3.Up;
		if ( !o.Spline && !LedgeTop( ref o, here, o.GapLo, o.GapHi, out canHang, out topNormal ) ) { obstacle.Type = ObstacleNone; return; }
		var down = Scene.Trace.Ray( here + Vector3.Up * 0.1f * Metre, here + Vector3.Down * 20 * Metre ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "water" ).Run();
		float floorZ = down.Hit ? down.HitPosition.z : here.z;
		if ( canHang ) canHang = FindHang( o.Position, o.Normal, out moveHangFree ); else moveHangFree = false;   // FindHangPosition (CatalystFaith.Corners.cs)
		obstacle = o; behind = BehindCheck( o, topNormal, canHang, Rotation.FromYaw( lastTraceYaw ), here, velocity, floorZ );
		if ( behind.CanVault ) obstacle.Type = 6; // VaultLedge
		// last, what the thing or a volume at the ledge forbids (0x142f02740): the kind of obstacle stays
		excluded = PamMovementExclusionEntity.At( Scene, o.Position );
		if ( (excluded & PamMovementExclusionEntity.Vault) != 0 || (o.Cant & TraversalFlags.Vault) != 0 ) behind.CanVault = false;
		if ( (excluded & PamMovementExclusionEntity.Hang) != 0 || (o.Cant & TraversalFlags.Climb) != 0 ) behind.CanHang = false;
		SpringboardRecordNow( here ); // the Springboard Processor's record (CatalystFaith.Springboard.cs)
	}

	/// <summary>Starts the vault: MovementSystem.VaultDatabase's row by the analysis (the game's pick, AntChoices.PickGame), its VaultDriver.</summary>
	bool BeginVault( Vector3 here, Vector3 v )
	{
		var t = FaithPoses.Table( "MovementSystem.VaultDatabase" ); if ( t is null ) return false;
		float speed = new Vector2( v.x, v.y ).Length;
		var b = behind;
		string pick = t.PickGame( n => n switch
		{
			"MovementSystem.Obstable.BehindHeight" => b.BehindHeight, "MovementSystem.LedgeDistance" => b.Distance, "MovementSystem.LedgeHeight" => b.Height,
			"Character.MovingSpeedXZ" => speed, "MovementSystem.Obstacle.RealObstacleHeight" => b.Real, "MovementSystem.Obstacle.Type" => 6,
			"Movementsystem.Obstacle.LandDistance" => b.LandDistance, "MovementSystem.Obstacle.BehindLength" => b.BehindLength,
			"MovementSystem.Obstacle.CanStandBehind" => b.CanStandBehind ? 1 : 0, _ => 0,
		} );
		// a row may be a random chooser of sequences (VaultOverHighFastRandom); one is drawn by its weights
		if ( (FaithPoses.Sequence( pick ) ?? FaithPoses.RandomRow( pick, vaultRandom )) is not { Vault: { } } q ) { vaultNote = $"no vault row ({pick ?? "none"}, score {t.LastScore})"; return false; }
		vault = q; vaultTick = 0; vaultYaw = YawOf( b.Across ); vaultHeave = false; LayerHolds( Holding.Obstacle, obstacle.Thing, obstacle.Shape ); SpringboardFromVault( here );
		vaultL = b.Top; vaultE = q.VaultEnd?.EndsWith( "Min" ) == true ? b.Min : b.Max;
		vaultJ0 = here + Rotation.FromYaw( vaultYaw ) * ConnectModel( q, 0 ); vaultB = here;
		// the VaultController (0x142f1f730): before the align the clip plays at the rate that brings Connect to the ledge when she gets there
		// (its time to StartFullAlignTick over hers: the way to the ledge at her speed toward it, at least 3 m/s), clamped to the row's
		// pre-align ratios; the end speed is her horizontal speed clamped to the row's end speeds
		var rates = q.VaultRates ?? (1, 1, 1, 1, 0, 100);
		var toLedge = (vaultL - here) / Metre; float along = toLedge.Length > 1e-4f ? Vector3.Dot( v, toLedge.Normal ) : 0;
		float herTime = MathF.Max( 0.1f, toLedge.Length / MathF.Max( 3, along ) ), clipTime = MathF.Max( 0.1f, q.Vault.Value.Start / 60 );
		vaultPre = Math.Clamp( clipTime / herTime, rates.PreMin, MathF.Max( rates.PreMin, rates.PreMax ) );
		vaultEndSpeed = Math.Clamp( speed, rates.EndMin, MathF.Max( rates.EndMin, rates.EndMax ) ); vaultPost = 1; vaultPostSet = false;
		arc = null; meant = null; airSeq = null; falls = false; landPrepare = 0; airborne = true; wall = null;
		Change( 10 ); shows = Shows.Vault; node = -1; vaultNote = q.Name;
		return true;
	}

	/// <summary>The Connect joint's model-space position at a tick of a sequence (its parents' chain from the clip piece playing then).</summary>
	Vector3 ConnectModel( FaithSequence q, float tick ) => ConnectModelT( q, tick ).Position;

	/// <summary>The Connect joint in her model at a sequence tick: place and turn.</summary>
	Transform ConnectModelT( FaithSequence q, float tick )
	{
		int connect = Array.IndexOf( FaithPoses.Bones ?? Array.Empty<string>(), "Connect" ); if ( connect < 0 ) return global::Transform.Zero;
		float f = tick * 0.5f; var cut = q.Cuts.LastOrDefault( c => f >= c.At ) ?? q.Cuts.FirstOrDefault(); if ( cut is null || FaithPoses.Get( cut.Clip ) is not { } clip ) return global::Transform.Zero;
		float time = SequenceFrame( cut, tick ) / clip.Rate; var parents = FaithPoses.Parents;
		var chain = new System.Collections.Generic.List<int>(); for ( int b = connect; b >= 0 && chain.Count < 64; b = parents[b] ) chain.Add( b );
		var m = global::Transform.Zero; bool first = true;
		for ( int i = chain.Count - 1; i >= 0; i-- ) { var l = SampleBone( clip, time, chain[i] ); m = first ? l : m.ToWorld( l ); first = false; }
		return m;
	}

	/// <summary>
	/// A vault tick (the VaultDriver, 0x142f10b60): until EndFullAlignTick she is placed so Connect slides from where it began onto the ledge
	/// by StartFullAlignTick and stays there; after it she goes from that place to the end (the floor behind, or the top for vaults onto),
	/// evenly along the ground and by powf(share, 1.5) in height after the extra-height ticks, the rise or drop no faster than 6 m/s over the
	/// time left. Placed directly, as the game does. Out at the sequence's end (or EndBranch): onto her floor, else falling.
	/// </summary>
	Vector3 VaultStep( Vector3 here, float dt )
	{
		var q = vault; var vd = q.Vault.Value; float len = MathF.Max( q.Ticks, 1 );
		// the controller's rate: pre-align before StartFullAlignTick, 1 while aligned, post-align after EndFullAlignTick. The post-align rate's
		// own code is not read: the end speed over the clip's own speed from there to the end, clamped to the row's post-align ratios (OURS)
		if ( vaultTick > vd.End && !vaultPostSet )
		{
			var rates = q.VaultRates ?? (1, 1, 1, 1, 0, 100); float way = new Vector2( vaultE.x - vaultB.x, vaultE.y - vaultB.y ).Length / Metre, time = MathF.Max( 1e-3f, (len - vd.End) / 60 );
			vaultPost = way > 1e-3f ? Math.Clamp( vaultEndSpeed / (way / time), rates.PostMin, MathF.Max( rates.PostMin, rates.PostMax ) ) : 1; vaultPostSet = true;
		}
		float before = vaultTick; vaultTick += dt * 60 * (vaultTick < vd.Start ? vaultPre : vaultTick > vd.End ? vaultPost : 1);
		// a window that is a single tick (StopBranch 17..17) counts when this step passes it
		bool Crossed( string w ) => q.Branches.Any( b => b.What == w && before <= b.To && vaultTick >= b.From );
		// the Vault node into Springboard: Space held in SpringboardHoldBranch (and the springboard-object windows), pressed in SpringboardBranch,
		// with VaultToSpringboard.IsAllowed (CatalystFaith.Springboard.cs)
		bool holdWindow = q.Open( "SpringboardHoldBranch", vaultTick ) || q.Open( "SpringboardObjectHoldBranchOut", vaultTick );
		bool pressWindow = q.Open( "SpringboardBranch", vaultTick ) || q.Open( "SpringboardObjectBranchOut", vaultTick );
		if ( ((held.Jump && holdWindow) || (JumpPressed && pressWindow)) && VaultToSpringboard() && BeginSpringboard( here, dt ) is { } sprung ) return sprung;
		float p = Math.Clamp( vaultTick / len, 0, 1 ), s = vd.Start / len, e = vd.End / len, x = Math.Clamp( (vd.End + vd.Extra) / len, 0, 1 );
		var r = Rotation.FromYaw( vaultYaw ); Vector3 to;
		if ( p <= e )
		{
			float f = s > 1e-4f ? Math.Clamp( p / s, 0, 1 ) : 1;
			var target = vaultJ0 + (vaultL - vaultJ0) * f; to = target - r * ConnectModel( q, vaultTick ); vaultB = to;
		}
		else
		{
			float a = Math.Clamp( (p - e) / MathF.Max( 1 - e, 1e-4f ), 0, 1 ), b = Math.Clamp( (p - x) / MathF.Max( 1 - x, 1e-4f ), 0, 1 );
			float dy = (vaultE.z - vaultB.z) / Metre, timeLeft = (1 - e) * len / 60 / MathF.Max( vaultPost, 1e-3f ), scale = MathF.Abs( dy ) > 1e-5f && timeLeft > 1e-5f ? MathF.Min( 1, 6 * timeLeft / MathF.Abs( dy ) ) : 1;
			to = new Vector3( vaultB.x + (vaultE.x - vaultB.x) * a, vaultB.y + (vaultE.y - vaultB.y) * a, vaultB.z + (vaultE.z - vaultB.z) * scale * MathF.Pow( b, 1.5f ) );
		}
		var v = (to - here) / Metre / dt;
		// VaultStop (the Vault node, windows VaultStopBranch / StopBranch, IF !Input.Moving & !CanNotStand): VaultStopSeq, whose VaultStopDriver
		// pins Connect on the vault's obstacle point and ends her there (LedgePosition = EndPosition = VaultObstacle.Position)
		if ( q.Name != "VaultStopSeq" && held.Move.Length < 1e-4f && (Crossed( "VaultStopBranch" ) || Crossed( "StopBranch" )) && CanStand()
			&& FaithPoses.Sequence( "VaultStopSeq" ) is { Vault: { } } stop )
		{
			var yaw = vaultYaw; vault = stop; vaultTick = 0; vaultYaw = yaw; vaultJ0 = here + Rotation.FromYaw( yaw ) * ConnectModel( stop, 0 ); vaultB = here;
			vaultE = vaultL; vaultPre = 1; vaultPost = 1; vaultPostSet = true; Change( 10 ); vaultNote = stop.Name;
			return Vector3.Zero;
		}
		// no room to stand where she comes out (MovementSystem.CanNotStand), on a floor: the Vault node's Crouch IF !Input.Moving / CrouchWalk
		// (StopBranch, EndBranch; BlendCurve 20); the HangHeaveUp node's Crouch (MoveOut, CrouchOut; no blend of its own). A vent.
		bool crouchWindow = vaultHeave ? q.Open( "MoveOut", vaultTick ) || q.Open( "CrouchOut", vaultTick ) : q.Open( "StopBranch", vaultTick ) || q.Open( "EndBranch", vaultTick ) || vaultTick >= q.Ticks;
		if ( crouchWindow && !CanStand() && FloorCrouched() is not null )
		{
			if ( !vaultHeave ) Change( 20 ); vaultNote += " > crouch";
			vault = null; vaultHeave = false; airborne = false; velocity = v.WithZ( 0 ); ducks = Ducks.Crouch; low = true; slideToCrouchTick = -1; shows = Shows.Stand;   // the pose code goes into the crouch
			return v.WithZ( 0 ) * Metre;
		}
		// the HangHeaveUp node's Locomotion IF Input.LeftStickForward in its MoveOut (TimeScaleBlend 16)
		if ( vaultHeave && q.Open( "MoveOut", vaultTick ) && held.Move.x > 0.5f && Floor() is not null && CanStand() )
		{
			vault = null; vaultHeave = false; airborne = false; velocity = v.WithZ( 0 ); Change( 16 ); shows = Shows.Stand; vaultNote += " > run";
			return v.WithZ( 0 ) * Metre;
		}
		bool ended = vaultTick >= q.Ticks || q.Open( "EndBranch", vaultTick ) || (q.Name == "VaultStopSeq" && held.Move.Length > 1e-4f && q.Open( "MoveOut", vaultTick ));
		// the Vault node's bar ahead or beam at her feet, in EndBranch (CatalystFaith.Bars.cs)
		if ( !vaultHeave && q.Open( "EndBranch", vaultTick ) && IntoBar( to, v, dt, "vault", true, true, floorAllowed: false ) is { } onBar ) return onBar;
		if ( ended || (q.Open( "FallOut", vaultTick ) && Floor() is null && p > e) )
		{
			// out at the speed she went from the align to the end (the placement's last step is short once the clip has reached its end)
			float way = new Vector2( vaultE.x - vaultB.x, vaultE.y - vaultB.y ).Length / Metre, postTime = MathF.Max( 1e-3f, (q.Ticks - vd.End) / 60 / MathF.Max( vaultPost, 1e-3f ) );
			var flatDir = (vaultE - vaultB).WithZ( 0 ); if ( flatDir.Length > 1e-3f ) v = (flatDir.Normal * (way / postTime)).WithZ( v.z );
			vault = null; vaultHeave = false; if ( shows == Shows.Vault ) shows = Shows.Air;
			if ( Floor() is not null ) { airborne = false; velocity = v.WithZ( 0 ); Change( 10 ); shows = Shows.Stand; return v.WithZ( 0 ) * Metre; }
			return FallFrom( here, v, dt );
		}
		// the Vault node's Pipe / Ladder ahead (facing it; any time, after its windowed ways: CatalystFaith.Rails.cs)
		if ( RailAhead( here, v, "vault" ) is { } onRail ) return onRail;
		velocity = v; WorldPosition = to; return Vector3.Zero; // placed directly (0x142f3d880); the collision move below does nothing
	}
}
