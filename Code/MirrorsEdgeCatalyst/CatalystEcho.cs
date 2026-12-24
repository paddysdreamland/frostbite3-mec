using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The light an Echo is made of (<see cref="EchoLook"/>): he flashes with every blow and goes on to the next colour, and flickers out with
/// the last. It is on the object of the body's first mesh, so that it goes on after his death, and each machine has its own.
/// </summary>
[Alias( "Catalyst.CatalystEcho" )]
public sealed class CatalystEcho : Component
{
	EchoLook look; SkinnedModelRenderer body; CatalystMount host; readonly List<Material> lights = new(); readonly List<(ModelRenderer Part, int Slot)> left = new();
	float stage, until, flash = -1, ends = -1; bool burst, shown; RealTimeUntil looks;

	internal static CatalystEcho Put( CatalystMount host, EchoLook look, SkinnedModelRenderer body )
	{
		if ( look is null || !body.IsValid() ) return null; if ( body.GetComponent<CatalystEcho>() is { } had ) return had;
		var e = body.AddComponent<CatalystEcho>(); e.Flags |= ComponentFlags.NotNetworked | ComponentFlags.NotSaved; (e.host, e.look, e.body) = (host, look, body);
		foreach ( var part in body.GameObject.Parent.Children ) if ( part.Name.StartsWith( "body" ) && part.GetComponent<ModelRenderer>() is { Model: { } m } r ) for ( int i = 0; i < m.Materials.Length; i++ ) e.left.Add( (r, i) );
		return e;
	}

	/// <summary>A blow he survives. The colours go on to where the game stops them, or to their end.</summary>
	internal void Struck() { if ( ends >= 0 ) return; flash = 0; until = look.Stops.Where( s => s > stage + 0.01f ).DefaultIfEmpty( 1 ).First(); }
	/// <summary>The last one.</summary>
	internal void Ends() { if ( ends < 0 ) ends = 0; }

	protected override void OnUpdate()
	{
		if ( look is null || !body.IsValid() ) return; float dt = Time.Delta;
		// each needs its light for itself; until the shader is there they have none of their own
		if ( left.Count > 0 && looks ) { looks = 0.3f; left.RemoveAll( Lit ); shown = false; }
		bool same = shown && stage >= until && flash < 0 && ends < 0; if ( same ) return; shown = true;
		stage = MathF.Min( stage + dt * look.Speed, MathF.Max( until, stage ) ); var by = System.Numerics.Vector4.One;
		if ( flash >= 0 && look.Flash is { } f ) { flash += dt; by = f.At( flash ); if ( flash > f.Lasts ) flash = -1; }
		if ( ends >= 0 && look.Ends is { } last )
		{
			ends += dt; by = last.At( ends );
			if ( !burst && ends >= look.EffectAt && look.Effect is not null ) { burst = true; var (r, hips) = (body, body.Model.Bones.GetBone( "Hips" )); Scene.GetSystem<CatalystEffects>()?.Follow( host, look.Effect, () => r.IsValid() && hips is not null && r.TryGetBoneTransform( hips, out var t ) ? t : null ); }
			// nothing is left of him, and nothing of him is in anybody's way
			if ( ends >= look.Lasts ) { foreach ( var part in body.GameObject.Parent.Children ) if ( part.GetComponent<ModelRenderer>() is { } r ) r.Enabled = false; Enabled = false; return; }
		}
		var c = look.Colour.At( stage ); var d = look.Damage?.At( stage ) ?? System.Numerics.Vector4.One; var colour = new Vector4( c.X * by.X, c.Y * by.Y, c.Z * by.Z, c.W * by.W );
		foreach ( var m in lights ) { LiftedMaterials.Set( m, EchoLook.ColourName, colour ); LiftedMaterials.Set( m, EchoLook.DamageName, new Vector4( d.X, d.Y, d.Z, d.W ) ); }
	}

	bool Lit( (ModelRenderer Part, int Slot) of )
	{
		if ( !of.Part.IsValid() ) return true; var now = of.Part.Materials.GetOverride( of.Slot ) ?? of.Part.Model.Materials.ElementAtOrDefault( of.Slot );
		if ( LiftedMaterials.OwnLight( now ) is not { } own ) return false; of.Part.Materials.SetOverride( of.Slot, own ); lights.Add( own ); return true;
	}
}
