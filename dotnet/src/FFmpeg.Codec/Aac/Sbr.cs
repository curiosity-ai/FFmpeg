using FFmpeg.Util;
namespace FFmpeg.Codec.Aac;
internal sealed class SbrContext(ElementType type)
{
    public ElementType T = type;
    public void Reset() { }
    public SbrContext Clone() => this;
    public void Repeat(ElementType t, bool s, bool ps) { }
}
internal sealed partial class AacDecoder
{
    void ApplySbr(SbrContext sbr, ChannelElement che, ElementType t, bool short960) { }
    void ReadSbr(ref BitReader br, ChannelElement che, bool crc, int count, ElementType type) => br.Skip(8 * count - 4);
}
