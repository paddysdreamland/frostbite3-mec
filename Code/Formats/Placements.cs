using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>An effect that stands somewhere and goes on by itself: a dripping pipe, sparks, birds (EffectReferenceObjectData).</summary>
public sealed class PlacedEffect { public string Effect; public Matrix4x4 Transform; public Carrier Carrier; }

/// <summary>A lamp with a flare that stands somewhere (LensFlareEntityData).</summary>
public sealed class PlacedFlare
{
	public LampFlare Flare; public Carrier Carrier; public int Group;
	/// <summary>Where it is, or where the thing is that has it, and then where on that.</summary>
	public Matrix4x4 Transform, On = Matrix4x4.Identity;
}

/// <summary>A ball of lit haze that stands somewhere: round a lamp, over a courtyard, above the whole skyline (SimpleVolumetricsEntityData).</summary>
public sealed class GlowBall
{
	/// <summary>What it shines with where it is thickest, in candela a square metre for as much haze as the ball is wide on one side.</summary>
	public Vector3 Emission;
	/// <summary>Metres. It thins out to its edge as (1 - r / radius) to the power of the exponent.</summary>
	public float Radius, Exponent;
	/// <summary>Whoever comes nearer to its middle than this sees less of it, 0 for never (FadeOutStartRadius; that it is meant this way round is our reading).</summary>
	public float Fades;
	public int Group; public Matrix4x4 Transform; public Carrier Carrier;
	/// <summary>What changes it while the level runs, and its colour and EmissionScale as placed (Emission is both together).</summary>
	public LightDrive Drive; public Vector3 Colour; public float Strength = 1;
}

/// <summary>
/// What is said of a door beside its leaf: the yaw between the leaf's mesh and the door's animation (PamAntDrivenMeshPartsEntityData), and what
/// its logic prefab is given: whether it works at all, and the sides it does not open from.
/// </summary>
public sealed record DoorLogic( float InitialYawRotationOffset, bool DisableLeftHingedApproach, bool DisableRightHingedApproach, bool Enabled );

/// <summary>One placed static model, in Frostbite world space (metres, Y up).</summary>
public struct Placement
{
	public string Blueprint;     // ObjectBlueprint name, null when the member names none
	public string Mesh;          // mesh EBX / MeshSet res name
	public Matrix4x4 Transform;  // row-vector: local * Transform = world
	public uint Variation;       // ObjectVariation name hash, 0 = the mesh's own materials
	public bool FromHavok;
	public bool Cloth;           // from a ClothObjectBlueprint
	public bool Hidden;          // there, but switched off until something in the story shows it
	public bool Loose;           // not part of the static world: no place in the light maps
	public int? Channel;         // the channel it shows, for a screen
	public int Group;            // the light group its glow follows, 0 for none
	public Carrier Carrier;      // what moves it, if it does not stay where it stands
	public DoorLogic Door;       // on the leaf of a door that can be opened; its hinge is its own origin
	public bool Mirrored => Transform.GetDeterminant() < 0;
}

public enum LightKind { Sphere, Spot, Rect }

/// <summary>
/// One layer light, as authored (memory: frosty-mec-layer-data). Spot and rect lights emit along
/// MINUS their transform's forward axis. Angles are full-cone degrees. Rectangular-shape rect
/// lights ignore OuterAngle and light their whole front hemisphere.
/// </summary>
public struct LightPlacement
{
	public LightKind Kind;
	public Matrix4x4 Transform;
	public Vector3 Color;           // linear RGB, already resolved from Temperature when that is the mode
	public float Intensity;         // Intensity * Dimmer, in the authored unit
	public bool Luminance;          // cd/m2 rather than lumens
	public float AttenuationRadius; // metres
	public float OuterAngle, InnerAngle;
	public bool RectangularShape;   // RectangularLightShape_Rectangular
	public float Width, Height;
	public int Group;               // time-of-day batch group; 0 = never switched
	public bool RadiosityOnly;      // AffectDiffuse and AffectSpecular both false
	public bool AffectRadiosity;    // feeds Enlighten's bounce at all
	public Vector3 RadiosityColorScale; // how strongly the light feeds Enlighten's bounce (0.3-2 seen; default 1)
	public bool CastShadows;
	public float ShadowCull, ShadowFade; // metres from the eye: no shadow past the first, from the second on it fades (0: not)
	public Carrier Carrier;         // what moves it, if anything
	public LightDrive Drive;        // what changes it while the level runs (the club's beat and colours), if anything
}

/// <summary>
/// A reflection volume of a layer (PbrBox/Sphere/DistantReflectionVolumeEntityData). The transform's rows carry HALF the box's
/// size (1,307 props stand exactly on the floor that gives, 192 on the other reading; 2026-12-15). Distances in metres.
/// None has a picture in the install: BakedTexture is empty on all 1,414, the game captures them while it runs.
/// </summary>
public struct ReflectionVolume
{
	public Matrix4x4 Transform;
	public Vector3 LocalOffset;     // from the middle to where it looks from, along the box's own axes
	public bool Distant;            // LocalIBLMode_Distant: a whole district, behind the local ones
	public bool Sphere;
	public float CaptureDistance, CaptureFade;
	public float Expand, Fade;      // how far its influence reaches past the box, and over what distance it fades in
	public bool CaptureSky;         // else it is see-through where it saw sky (CaptureSkyMask)
	public bool SkyVisibilityAsAO;
}
