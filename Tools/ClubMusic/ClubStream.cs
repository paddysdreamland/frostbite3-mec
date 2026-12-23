using NAudio.Wave;

namespace ClubMusic;

/// <summary>The club made as it is played: sixteen-bit stereo, the same in both ears.</summary>
sealed class ClubStream( ClubSound club ) : IWaveProvider
{
	public WaveFormat WaveFormat { get; } = new( ClubSound.Rate, 16, 2 );
	/// <summary>1 = the mount's level, which can be more than sixteen bits hold; 0.5 never is.</summary>
	public volatile float Volume = 0.5f;

	readonly float[] step = new float[ClubSound.Step]; int left;

	public int Read( byte[] buffer, int offset, int count )
	{
		int frames = count / 4; float volume = Volume;
		for ( int f = 0; f < frames; f++ )
		{
			if ( left == 0 ) { club.Make( step, step.Length ); left = step.Length; }
			short s = (short)Math.Clamp( step[step.Length - left--] * volume * 32767f, -32768f, 32767f );
			buffer[offset++] = (byte)s; buffer[offset++] = (byte)(s >> 8); buffer[offset++] = (byte)s; buffer[offset++] = (byte)(s >> 8);
		}
		return frames * 4;
	}
}
