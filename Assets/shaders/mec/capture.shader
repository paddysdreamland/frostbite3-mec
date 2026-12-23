// One face of a reflection capture, in linear light: what the capture camera saw, and in alpha whether it saw anything.
// HEADER: Description = "Catalyst mount: reflection capture, colour and coverage";

// Catalyst's local reflection volumes are see-through where they saw the open sky or past their capture distance: the
// district's distant volume shows there. Colour comes out premultiplied. Our own code.

import sbox.post.v1;

public struct CatalystCaptureFace : IPostProcess
{
	[Attribute( "ColorBuffer" )] Texture2D SceneColor;
	float KeepSky = 0;        // 1: the sky belongs to the capture (CaptureSky)
	float FadeDistance = 0;   // units over which it fades out before its capture distance (CaptureFadeDistance)

	public float4 Shade( PostInput i )
	{
		float2 uv = CalculateViewportUv( i.Position.xy );
		float3 color = max( SceneColor.SampleLevel( g_sBilinearClamp, uv, 0 ).rgb, 0 );
		color = select( isnan( color ), 0.0f, min( color, 60000.0f ) );
		if ( KeepSky > 0 ) return float4( color, 1 );

		float depth = dot( i.WorldPosition( uv ) - g_vCameraPositionWs, g_vCameraDirWs );
		float seen = depth >= g_flFarPlane * 0.995f ? 0 : 1;
		if ( FadeDistance > 0 ) seen *= saturate( ( g_flFarPlane - depth ) / FadeDistance );
		return float4( color * seen, seen );
	}
}
