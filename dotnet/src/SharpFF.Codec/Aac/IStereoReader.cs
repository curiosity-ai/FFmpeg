namespace SharpFF.Codec.Aac;

/// <summary>Reads the SBR extension of a frame to find out whether a mono stream has parametric stereo.</summary>
internal interface IStereoReader
{
    int SampleRate { get; }
    bool Started { get; }
    bool PsStarted { get; }
    void ReadExtension(BitReader reader, bool crc, int size, ref bool ps);
    void StopPs();
}
