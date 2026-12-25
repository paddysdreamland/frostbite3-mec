using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The hang idles' additive layers (read 2026-12-21; splines/SPLINE_MAP 8, FAITH_MAP 2n):
// - a LayersControllerAsset's layer with BlendMode 1 is laid on additively. The ANT runtime (0x142ea0700 -> 0x142e77e00 -> 0x142e77c00:
//   BlendMode 0 0x142b15ac0 / masked 0x142b15bf0, else 0x142b99b30 / masked 0x142b99ca0, BlendMode 2 with the weight negated; the job
//   0x142bdc950): per joint the delta's rotation is nlerped from identity by the weight (its sign turned to agree with identity) and laid on
//   AFTER the pose's own (0x142bd39a0: base * delta), translations and float channels get weight x delta added (0x142bd5b20) - only where
//   both poses have the channel, times the mask's value for it;
// - the additive clips (ClipController Modes 7: 4 = additive) hold deltas: a joint without a track has none;
// - a mask (BlendMaskListAsset): each layout of DefaultDofSetKeys has a value for all its slots (DefaultValues), a BlendMask of MaskKeys
//   (DofSetKey, Values) overrides its layout slot by slot; slots are the rig's channels ("Bone.q", "Bone.t").
// The idles' layers: HangIdle(Right|Left)Layer (the ledge): HangIdle*AddBlendSpace, no mask; HangFreeIdle*Layer: HangIdleFree*AddBlendSpace,
// mask Faith_OnlyLegs_and_*Arm; HangIdle(Ladder|Pipe)*Layer: HangIdle*AddBlendSpace, mask Faith_ArmsAndHead. Their spaces run over
// HangIdle(Right|Left)Float (kernel 9b6a0800: the look phase), the signal limited per tick (0.01 up and down); each clip on its own clock,
// looping. Layer weight 1 (no signal). INFERRED: the layer's weight with the pose's own fade in and out (the mount blends nodes after the fact).
static class FaithAdditive
{
	public sealed class Mask { public float[] Rot, Pos; }
	public sealed class Clip { public string Name; public float Rate; public int Frames; public Dictionary<int, Transform[]> Bones = new(); }
	public sealed class Layer { public string Set; public FaithSequenceLine Space; public Mask Mask; public Clip[] Clips; }
	/// <summary>A layer's plain looping additive clip (no blend space): the clip, its mask and its weight (the layer's constant signal; 1 without one).</summary>
	public sealed class Plain { public Clip Clip; public Mask Mask; public float Weight; }

	/// <summary>
	/// Faith.Stand's Idle node plays NewLocoStandLayer (2026-12-22): layer 0 the stand pose (FaithStandPose_Chooser), then two looping additives -
	/// Loco_Stand_UpperBody_Add (mask Faith_UpperBody, no signal: weight 1) and CameraNoiseAdd (mask Faith_OnlyHead, signal Constant.0.5).
	/// </summary>
	public static Plain[] Stand { get { lock ( gate ) return stand; } }
	static Plain[] stand;
	/// <summary>CameraShakeAdd (UncontrolledSlideLayer's layer 1, mask Faith_ArmsAndHead): its weight comes from the slide (CatalystFaith.UncontrolledSlide.cs).</summary>
	public static Plain Shake { get { lock ( gate ) return shake; } }
	static Plain shake;

	/// <summary>The idles' layer sets with an additive layer.</summary>
	public static readonly string[] Sets = { "HangIdleRightLayer", "HangIdleLeftLayer", "HangFreeIdleRightLayer", "HangFreeIdleLeftLayer",
		"HangIdleLadderRightLayer", "HangIdleLadderLeftLayer", "HangIdlePipeRightLayer", "HangIdlePipeLeftLayer" };

	static readonly object gate = new();
	static Dictionary<string, Layer> layers;
	public static Layer Get( string set ) { lock ( gate ) return set is null ? null : layers?.GetValueOrDefault( set ); }
	/// <summary>Faith_ArmsAndHead: the arms, hands, neck and head, the camera joints' rotation (the line's switches' layer 1).</summary>
	public static Mask ArmsAndHead { get { lock ( gate ) return armsAndHead; } }
	static Mask armsAndHead;

	/// <summary>Reads the sets' additive layers (with the poses, FaithPoses.Load).</summary>
	public static void Read( AntPackage p, string[] bones )
	{
		var made = new Dictionary<string, Layer>(); var clips = new Dictionary<string, Clip>();
		foreach ( var set in Sets )
		{
			var lc = p.Find( "LayersControllerAsset", set ); if ( !lc.Valid ) continue;
			var ctrls = lc.Guids( "ControllerAssets" ); var masks = lc.Guids( "BlendMaskControllers" ); var modes = lc.Ints( "BlendModes" );
			for ( int i = 0; i < ctrls.Length && i < modes.Length; i++ )
			{
				if ( modes[i] != 1 || p.Find( ctrls[i] ) is not { Valid: true } c ) continue;
				if ( c.TypeName == "LoopingControllerAsset" ) c = p.Find( c.Guid( "SubjectControllerAsset" ) );
				if ( !c.Valid || c.TypeName != "SignalBlendSpaceControllerAsset" || FaithSequenceLine.Read( p, c.String( "__name" ) ) is not { } line ) continue;
				var mask = i < masks.Length && masks[i] != default && p.Find( masks[i] ) is { Valid: true } m ? ReadMask( p, m, bones ) : null;
				var cl = line.Sequence.Select( n => clips.TryGetValue( n, out var known ) ? known : clips[n] = ReadClip( p, n, bones ) ).ToArray();
				made[set] = new Layer { Set = set, Space = line, Mask = mask, Clips = cl };
				break;
			}
		}
		var ah = p.Find( "BlendMaskListAsset", "Faith_ArmsAndHead" ) is { Valid: true } ahl ? ReadMask( p, ahl, bones ) : null;
		// the stand idle's plain additives (BlendMode 1 over a ClipController); a signal is taken only where it is a constant (its Default)
		var st = new List<Plain>();
		if ( p.Find( "LayersControllerAsset", "NewLocoStandLayer" ) is { Valid: true } sl )
		{
			var ctrls = sl.Guids( "ControllerAssets" ); var masks = sl.Guids( "BlendMaskControllers" ); var signals = sl.Guids( "SignalAssets" ); var modes = sl.Ints( "BlendModes" );
			for ( int i = 0; i < ctrls.Length && i < modes.Length; i++ )
			{
				if ( modes[i] != 1 || p.Find( ctrls[i] ) is not { Valid: true } c ) continue;
				if ( c.TypeName == "LoopingControllerAsset" ) c = p.Find( c.Guid( "SubjectControllerAsset" ) );
				if ( !c.Valid || c.TypeName != "ClipControllerAsset" ) continue;
				float weight = 1;
				if ( i < signals.Length && signals[i] != default )
				{
					if ( p.Find( signals[i] ) is not { Valid: true } sig || !sig.String( "__name" ).StartsWith( "Constant." ) ) continue;   // a signal that changes: not read
					weight = sig.Float( "Default" );
				}
				string n = c.String( "__name" ); var clip = clips.TryGetValue( n, out var known ) ? known : clips[n] = ReadClip( p, n, bones );
				var mask = i < masks.Length && masks[i] != default && p.Find( masks[i] ) is { Valid: true } m ? ReadMask( p, m, bones ) : null;
				st.Add( new Plain { Clip = clip, Mask = mask, Weight = weight } );
			}
		}
		var sh = ReadClip( p, "CameraShakeAdd", bones ); lock ( gate ) shake = sh.Frames > 1 ? new Plain { Clip = sh, Mask = ah, Weight = 1 } : null;
		lock ( gate ) { layers = made; armsAndHead = ah; stand = st.ToArray(); }
	}

	/// <summary>Masks and additive clips by name (the balance beam's layers: Faith_UpperBody, Faith_UpperBody_NoCamera, BalanceWalkAddTorso).</summary>
	public static Mask MaskOf( string name ) { lock ( gate ) return name is null ? null : masksNamed?.GetValueOrDefault( name ); }
	public static Clip Delta( string name ) { lock ( gate ) return name is null ? null : clipsNamed?.GetValueOrDefault( name ); }
	static Dictionary<string, Mask> masksNamed; static Dictionary<string, Clip> clipsNamed;
	public static void ReadNamed( AntPackage p, string[] bones, IEnumerable<string> masks, IEnumerable<string> clips )
	{
		var mk = new Dictionary<string, Mask>(); var cl = new Dictionary<string, Clip>();
		foreach ( var n in masks.Where( n => n is not null ).Distinct() ) if ( p.Find( "BlendMaskListAsset", n ) is { Valid: true } m ) mk[n] = ReadMask( p, m, bones );
		foreach ( var n in clips.Distinct() ) if ( ReadClip( p, n, bones ) is { Frames: > 0 } c ) cl[n] = c;
		lock ( gate ) { masksNamed = mk; clipsNamed = cl; }
	}

	static Mask ReadMask( AntPackage p, AntPackage.Item list, string[] bones )
	{
		var byChannel = new Dictionary<string, float>();
		float Value( float[] f, int i ) { float v = f[i]; return v != 0 && MathF.Abs( v ) < 1e-30f ? BitConverter.SingleToInt32Bits( v ) : v; }   // an int field read as float
		string[] Slots( Guid layout ) => p.Find( layout ) is { Valid: true } l ? l.Items( "Slots" ).Select( s => s.String( "Name" ) ).ToArray() : Array.Empty<string>();
		var keys = list.Guids( "DefaultDofSetKeys" ); var values = list.Floats( "DefaultValues" );
		for ( int k = 0; k < keys.Length && k < values.Length; k++ ) foreach ( var s in Slots( keys[k] ) ) if ( !string.IsNullOrEmpty( s ) ) byChannel[s] = Value( values, k );
		foreach ( var bm in list.Guids( "MaskKeys" ).Select( p.Find ).Where( b => b.Valid ) )
		{
			var slots = Slots( bm.Guid( "DofSetKey" ) ); var v = bm.Floats( "Values" );
			for ( int s = 0; s < slots.Length && s < v.Length; s++ ) if ( !string.IsNullOrEmpty( slots[s] ) ) byChannel[slots[s]] = Value( v, s );
		}
		var mk = new Mask { Rot = new float[bones.Length], Pos = new float[bones.Length] };
		for ( int b = 0; b < bones.Length; b++ ) { mk.Rot[b] = byChannel.GetValueOrDefault( bones[b] + ".q" ); mk.Pos[b] = byChannel.GetValueOrDefault( bones[b] + ".t" ); }
		return mk;
	}

	static Clip ReadClip( AntPackage p, string controller, string[] bones )
	{
		var c = new Clip { Name = controller };
		if ( AntClip.Read( p, controller, "Faith" ) is not { Frames: > 0 } a ) return c;
		c.Rate = a.FrameRate > 0 ? a.FrameRate : 30; c.Frames = a.Frames;
		for ( int b = 0; b < bones.Length; b++ )
		{
			if ( !a.Rotations.ContainsKey( bones[b] ) && !a.Translations.ContainsKey( bones[b] ) ) continue;
			var all = new Transform[a.Frames];
			for ( int f = 0; f < a.Frames; f++ )
			{
				var dm = System.Numerics.Matrix4x4.CreateFromQuaternion( a.Rotation( bones[b], f ) ?? System.Numerics.Quaternion.Identity );
				dm.Translation = a.Translation( bones[b], f ) ?? System.Numerics.Vector3.Zero;
				all[f] = CatalystLevel.ToTransform( dm ).WithScale( 1 );
			}
			c.Bones[b] = all;
		}
		return c;
	}

	/// <summary>A clip's delta for a bone at a time (seconds, looping), or null where it has no track.</summary>
	public static Transform? At( Clip c, int bone, float seconds )
	{
		if ( c is null || c.Frames <= 0 || !c.Bones.TryGetValue( bone, out var all ) ) return null;
		if ( all.Length == 1 ) return all[0];
		float f = seconds * c.Rate % (all.Length - 1); if ( f < 0 ) f += all.Length - 1;
		int i = (int)f, j = Math.Min( i + 1, all.Length - 1 ); float u = f - i;
		return new Transform( Vector3.Lerp( all[i].Position, all[j].Position, u ), Rotation.Slerp( all[i].Rotation, all[j].Rotation, u ) );
	}

	/// <summary>The game's additive rotation (0x142bd39a0): identity nlerped toward the delta by the weight, the delta's sign agreeing with identity.</summary>
	public static Rotation Weighted( Rotation d, float w )
	{
		float sx = d.x, sy = d.y, sz = d.z, sw = d.w; if ( sw < 0 ) { sx = -sx; sy = -sy; sz = -sz; sw = -sw; }
		float x = sx * w, y = sy * w, z = sz * w, ww = 1 + (sw - 1) * w; float len = MathF.Sqrt( x * x + y * y + z * z + ww * ww );
		return len > 1e-6f ? new Rotation( x / len, y / len, z / len, ww / len ) : Rotation.Identity;
	}
}

public sealed partial class CatalystFaithMode
{
	float addSig = float.NaN, addTime; string addSet; string addNote = "-";
	/// <summary>The stand idle's additives: whether she is in the Idle node, their weight shown (with the pose's blend), the weight when that changed, their clock.</summary>
	bool standAddIdle; float standAddShown, standAddFrom, standAddTime;

	/// <summary>Lays a plain additive clip on a bone's local transform at a weight (as LayAdditive: base * nlerp(I, d, w m), position + d w m).</summary>
	static Transform LayPlain( Transform l, int b, FaithAdditive.Plain a, float seconds, float weight )
	{
		if ( weight <= 1e-4f || FaithAdditive.At( a.Clip, b, seconds ) is not { } d ) return l;
		float wr = weight * (a.Mask?.Rot[b] ?? 1), wp = weight * (a.Mask?.Pos[b] ?? 1);
		return new Transform( l.Position + d.Position * wp, l.Rotation * FaithAdditive.Weighted( d.Rotation, wr ) );
	}

	/// <summary>
	/// The idle's additive layer now: which set (the ledge's, the free hang's, the ladder's or the pipe's, by the side), its clips' deltas by the
	/// limited signal (HangIdle(Right|Left)Float = the look phase) and its mask; null where she is in no idle.
	/// </summary>
	(FaithAdditive.Layer Layer, (FaithAdditive.Clip Clip, float W)[] Items)? IdleAdditive( float dt )
	{
		string side = hangLeft ? "Left" : "Right";
		string set = rail == Rails.Idle && !hangSwitching && railLine is not null ? $"HangIdle{(railLine.Pipe ? "Pipe" : "Ladder")}{side}Layer"
			: shows == Shows.Hang && hang == Hangs.Idle && !hangSwitching ? (hangFree ? $"HangFreeIdle{side}Layer" : $"HangIdle{side}Layer") : null;
		if ( set != addSet ) { addSet = set; addSig = float.NaN; addTime = 0; }
		if ( FaithAdditive.Get( set ) is not { } layer ) { addNote = set is null ? "-" : $"{set}: none"; return null; }
		var sp = layer.Space; float want = Math.Clamp( hangPhase, 0, 1 ), ticks = dt * 60;
		addSig = float.IsNaN( addSig ) ? want : addSig + Math.Clamp( want - addSig, -sp.XDec * ticks, sp.XInc * ticks );
		addTime += dt;
		var w = sp.Weights( addSig ); var items = new List<(FaithAdditive.Clip, float)>();
		for ( int i = 0; i < w.Length && i < layer.Clips.Length; i++ ) if ( w[i] > 1e-4f ) items.Add( (layer.Clips[i], w[i]) );
		addNote = $"{set} sig {addSig:0.00}: " + string.Join( " ", items.Select( x => $"{x.Item1.Name}:{x.Item2:0.00}({x.Item1.Bones.Count} bones)" ) );
		return (layer, items.ToArray());
	}

	/// <summary>Lays the idle's additive layer on a bone's local transform at a weight (FaithAdditive: base * nlerp(I, d, w m), position + d w m).</summary>
	static Transform LayAdditive( Transform l, int b, (FaithAdditive.Layer Layer, (FaithAdditive.Clip Clip, float W)[] Items) add, float seconds, float weight )
	{
		if ( weight <= 1e-4f ) return l;
		// the space's clips blended: their deltas averaged by the weights (positions summed, rotations nlerped, untracked = identity)
		Vector3 pos = Vector3.Zero; var q = System.Numerics.Vector4.Zero; bool any = false;
		foreach ( var (c, w) in add.Items )
		{
			var d = FaithAdditive.At( c, b, seconds ); var r = d?.Rotation ?? Rotation.Identity; pos += (d?.Position ?? Vector3.Zero) * w;
			var v = new System.Numerics.Vector4( r.x, r.y, r.z, r.w ); if ( System.Numerics.Vector4.Dot( v, q ) < 0 ) v = -v; q += v * w; any |= d is not null;
		}
		if ( !any ) return l;
		float len = q.Length(); var rot = len > 1e-6f ? new Rotation( q.X / len, q.Y / len, q.Z / len, q.W / len ) : Rotation.Identity;
		float wr = weight * (add.Layer.Mask?.Rot[b] ?? 1), wp = weight * (add.Layer.Mask?.Pos[b] ?? 1);
		return new Transform( l.Position + pos * wp, l.Rotation * FaithAdditive.Weighted( rot, wr ) );
	}
}
