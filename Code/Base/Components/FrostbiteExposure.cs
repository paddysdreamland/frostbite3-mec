using System;
using System.Linq;
using Sandbox;
using Sandbox.Rendering;

namespace Frostbite3.Base;

/// <summary>
/// The mount's exposure meter, part of the s&amp;box translation layer: s&amp;box's own meter reads only
/// 2^-8..2^5 of luminance and puts the median on 0.18, so a dark Catalyst night pins it at its floor.
/// This one histograms the HDR frame (after transparents, before post) across Catalyst's whole EV range, and
/// <see cref="CatalystLevel"/> turns it into an exposure with Catalyst's settings (darkest/brightest 30%
/// excluded, EV -6..16, 0.4/0.3 s adaptation). See mec/exposure_cs.shader.
/// </summary>
[Hide]
[Alias( "Catalyst.CatalystExposure", "Frostbite3.MirrorsEdgeCatalyst.CatalystExposure" )]
public sealed class FrostbiteExposure : BasePostProcess
{
	public const int Bins = 128;
	public const string Shader = "shaders/mec/exposure_cs";

	static ComputeShader compute;
	GpuBuffer<uint> histogram;
	CommandList pass;
	uint[] previous;
	bool reading;

	/// <summary>Pixels per bin since the previous readback, and the log2 range they cover. Null until two reads.</summary>
	public float[] Counts { get; private set; }
	public float LogMin { get; private set; }
	public float LogMax { get; private set; }
	/// <summary>Bumps on every new <see cref="Counts"/>.</summary>
	public int Generation { get; private set; }

	public override void Render()
	{
		var level = Scene.GetAllComponents<FrostbiteLevel>().FirstOrDefault();
		if ( level is null || !level.MeterRange( out var logMin, out var logMax, out var meterScale ) ) return;

		compute ??= new ComputeShader( Shader );
		histogram ??= new GpuBuffer<uint>( Bins, GpuBuffer.UsageFlags.Structured, "Catalyst exposure histogram" );
		pass ??= new CommandList( "Catalyst Exposure Meter" );

		pass.Reset();
		pass.Attributes.GrabFrameTexture( "ColorBuffer" );
		pass.Attributes.Set( "Histogram", histogram );
		pass.Attributes.Set( "LogMin", logMin );
		pass.Attributes.Set( "LogMax", logMax );
		pass.Attributes.Set( "MeterScale", meterScale );
		pass.DispatchCompute( compute, pass.ViewportSizeScaled( 2 ) );
		InsertCommandList( pass, Stage.AfterTransparent, 10000, "Catalyst Exposure Meter" );

		if ( reading ) return;
		reading = true;
		histogram.GetDataAsync<uint>( data =>
		{
			var now = data.ToArray();
			if ( previous is not null && now.Length == previous.Length )
			{
				var counts = new float[now.Length];
				for ( int i = 0; i < now.Length; i++ ) counts[i] = unchecked(now[i] - previous[i]);
				Counts = counts;
				LogMin = logMin;
				LogMax = logMax;
				Generation++;
			}
			previous = now;
			reading = false;
		} );
	}

	protected override void OnDestroy()
	{
		histogram?.Dispose();
		histogram = null;
		base.OnDestroy();
	}
}
