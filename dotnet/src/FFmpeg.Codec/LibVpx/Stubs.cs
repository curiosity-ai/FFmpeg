namespace FFmpeg.Codec.LibVpx;
internal struct TplStats { public long IntraCost, McDepCost; }
internal sealed class TplFrame { public bool IsValid; public int Stride; public TplStats[] Blocks = []; }
internal sealed class TplModel { public const int MaxGopSize = 52; public readonly TplFrame[] Stats = new TplFrame[MaxGopSize]; public TplModel() { for (int i = 0; i < MaxGopSize; i++) Stats[i] = new(); } }
internal sealed partial class Vp9Encoder
{
    private void InitFirstPass() => throw new NotSupportedException();
    private void InitSecondPass() => throw new NotSupportedException();
    private void FirstPass(LookaheadEntry e) => throw new NotSupportedException();
    private void GetSecondPassParameters() => throw new NotSupportedException();
    private void UpdateTwoPassAfter() => throw new NotSupportedException();
    private void FilterSource(int d) => throw new NotSupportedException();
    private void SetupTplStats() => throw new NotSupportedException();
}
