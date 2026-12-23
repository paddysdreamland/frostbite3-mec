using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>LocalWindForceConeEntityData or ...Sphere...: strength in metres a second, less than nothing for one that sucks. Half angles, radians.</summary>
public struct LocalWind
{
	public Vector3 Position, Direction;                    // no direction: away from the middle, all ways
	public float Strength, Hardness, Variation, VariationRate, MicroVariation, Inner, Reach, InnerAngle, OuterAngle;
}

