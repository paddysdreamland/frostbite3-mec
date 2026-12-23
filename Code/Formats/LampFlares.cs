using System;
using System.Collections.Generic;
using System.Linq;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace Frostbite3.Formats;

/// <summary>
/// The flare of a lamp that stands somewhere or is worn on a helmet (LensFlareEntityData). Like the sun's it is put together from pictures on
/// the line from the light through the middle of the screen, but these also change with how far off it is and from which side one looks.
/// </summary>
public sealed class LampFlare
{
	public sealed class Element
	{
		public string Shader; public float Wide, High, Ray;
		/// <summary>Each a x^3 + b x^2 + c x + d: over how much is hidden, how far from the middle of the screen, the angle, the distance.</summary>
		public Vec4 SizeHidden, SizeAway, SizeAngle, SizeFar, AlphaHidden, AlphaAway, AlphaAngle, AlphaFar;
		/// <summary>The distance in metres that is 1 in the curves.</summary>
		public float SizeFarMost, AlphaFarMost;
		public readonly List<(string Name, float[] Value)> Parameters = new();
	}

	public float Dimmer = 1, Occluder; public readonly List<Element> Elements = new();
	/// <summary>Where it is worn: a bone by the hash of its name, and the place as seen from whoever wears it.</summary>
	public uint Bone; public Vec3 Offset;
	/// <summary>From farther off there is nothing of it to be seen, in metres.</summary>
	public float Most => Elements.Count == 0 ? 0 : Elements.Max( e => MathF.Max( e.AlphaFarMost, 1 ) );

	public static float Curve( Vec4 c, float x ) => ((c.X * x + c.Y) * x + c.Z) * x + c.W;

	public static LampFlare Read( FrostbiteFileSystem fs, EbxObject o )
	{
		if ( o is null ) return null; float F( EbxObject e, string n, float otherwise = 0 ) => e[n] is { } v ? Convert.ToSingle( v ) : otherwise; var made = new LampFlare { Dimmer = F( o, "Dimmer", 1 ), Occluder = F( o, "OccluderSize" ) };
		foreach ( var e in o.List( "Elements" ).OfType<EbxObject>() )
		{
			if ( e["EnableElement"] is false || e["Shader"] is not EbxObject look || look["Shader"] is not EbxPointer { Kind: EbxPointerKind.External } q || !fs.EbxByGuid.TryGetValue( q.FileGuid, out var shader ) ) continue; Vec4 C( string n ) => FxRecipe.ToVec4( e[n] ); var size = e.Get<EbxObject>( "Size" );
			var part = new Element { Shader = shader, Wide = size is null ? 0 : F( size, "x" ), High = size is null ? 0 : F( size, "y" ), Ray = F( e, "RayDistance" ), SizeFarMost = F( e, "SizeCamDistMax", 1 ), AlphaFarMost = F( e, "AlphaCamDistMax", 1 ),
				SizeHidden = C( "SizeOccluderCurve" ), SizeAway = C( "SizeScreenPosCurve" ), SizeAngle = C( "SizeAngleCurve" ), SizeFar = C( "SizeCamDistCurve" ), AlphaHidden = C( "AlphaOccluderCurve" ), AlphaAway = C( "AlphaScreenPosCurve" ), AlphaAngle = C( "AlphaAngleCurve" ), AlphaFar = C( "AlphaCamDistCurve" ) };
			foreach ( var p in look.List( "VectorParameters" ).OfType<EbxObject>() ) if ( p["ParameterName"]?.ToString() is { } name ) { var v = FxRecipe.ToVec4( p["Value"] ); part.Parameters.Add( (name, [v.X, v.Y, v.Z, v.W]) ); }
			made.Elements.Add( part );
		}
		return made.Elements.Count == 0 ? null : made;
	}

	/// <summary>
	/// The flares of the others sit on the lamps of their helmets to the millimetre. The Enforcers' is down for a place behind the joint of the head, deep inside
	/// it, where nobody could ever see it, while the lamp that glows is beside the goggles on the right. It goes there (user report 2026-12-17; measured on the
	/// helmet and its glow map, ours).
	/// </summary>
	internal static Vec3 OnHelmet( Vec3 said ) => said.Z < -0.04f && said.X is < -0.03f and > -0.04f ? new( -0.096f, 0.065f, 0.112f ) : said;

	/// <summary>The lamps somebody wears (LensFlareAttachments of PamCustomizeCharacterData).</summary>
	public static List<LampFlare> Worn( FrostbiteFileSystem fs, string customization )
	{
		var all = new List<LampFlare>(); if ( fs.ReadEbx( customization ) is not { Root: { } root } p ) return all;
		foreach ( var a in root.List( "LensFlareAttachments" ).OfType<EbxObject>() ) if ( Read( fs, p.Resolve( a["LensFlareEntity"] ) ) is { } flare ) { flare.Bone = unchecked( (uint)Convert.ToInt64( a["BoneID"] ) ); flare.Offset = OnHelmet( FxRecipe.ToVec3( a["Offset"] ) ); all.Add( flare ); }
		return all;
	}
}
