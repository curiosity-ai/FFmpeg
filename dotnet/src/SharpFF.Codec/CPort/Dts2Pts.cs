// Port of libavcodec/bsf/dts2pts.c, ff_h264_init_poc() and ff_hevc_compute_poc2() (LGPL-2.1-or-later).
#nullable disable
using System;
using System.Collections.Generic;
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal partial class Cbs
{
    internal static FFBitStreamFilter Dts2PtsFilter() => new()
    {
        p = new() { name = "dts2pts", codec_ids = PS32.Of([(int)CodecId.H264, (int)CodecId.Hevc, 0]) }, new_priv = static () => new Dts2Pts(),
        init = static c => ((Dts2Pts)c.priv_data).Init(c),
        flush = static c => ((Dts2Pts)c.priv_data).Flush(),
        close = static c => ((Dts2Pts)c.priv_data).Close(),
        filter = static (c, p) => ((Dts2Pts)c.priv_data).Filter(p),
    };

    /// <summary>Derives presentation timestamps by reordering the decoding timestamps.</summary>
    private sealed class Dts2Pts
    {
        /// <summary>Timestamps of this many damaged frames are kept before the oldest are dropped.</summary>
        private const int MaxDamagedFrames = 32;

        private sealed class Node { public long Dts, Duration, Serial; public int Poc, Gop; }
        private record struct Frame(AVPacket Packet, int Poc, int PocDiff, int Gop);

        // the tree of the C code: ascending by (Poc, Gop)
        private readonly List<Node> _nodes = [];
        private readonly Stack<Node> _free = [];
        private readonly Queue<Frame> _fifo = new();
        private readonly CodedBitstreamFragment _au = new();
        private readonly List<Node> _rekey = [];
        private AVBSFContext _c;
        private CodedBitstreamContext _cbc;
        private bool _hevc, _eof;
        private int _fifoSize, _pending, _nbFrame, _gop;
        private long _serial;

        // H.264
        private int _pocLsb, _pocMsb, _deltaPocBottom, _deltaPoc0, _deltaPoc1, _frameNum, _prevPocMsb, _prevPocLsb, _frameNumOffset, _prevFrameNumOffset, _prevFrameNum;
        private int _pocDiff, _lastPoc, _highestPoc, _structure;
        private bool _frameMbsOnly;
        // HEVC
        private int _hevcGop, _pocTid0;

        private static int Compare(int poc, int gop, Node n) { int r = poc.CompareTo(n.Poc); return r != 0 ? r : gop.CompareTo(n.Gop); }

        /// <summary>The index of the node, or the complement of the place where it would go.</summary>
        private int Find(int poc, int gop)
        {
            int lo = 0, hi = _nodes.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1, r = Compare(poc, gop, _nodes[mid]);
                if (r == 0) return mid;
                if (r < 0) hi = mid - 1; else lo = mid + 1;
            }
            return ~lo;
        }

        private void Insert(long ts, long duration, int poc, int pocDiff, int gop)
        {
            for (int i = 0; i < pocDiff; i++)
            {
                if (i != 0 && ts != long.MinValue) ts += duration / pocDiff;
                int at = Find(poc, gop);
                Node n;
                if (at >= 0) n = _nodes[at];
                else
                {
                    n = _free.TryPop(out var f) ? f : new();
                    _nodes.Insert(~at, n);
                }
                (n.Dts, n.Duration, n.Poc, n.Gop, n.Serial) = (ts, duration, poc++, gop, _serial++);
            }
        }

        private void RemoveAt(int i) { _free.Push(_nodes[i]); _nodes.RemoveAt(i); }
        private void DecreasePocs(int by) { foreach (var n in _nodes) n.Poc -= by; }
        private void Say(LogLevel level, string s) => Log.Write(level, $"[dts2pts @ 0x0] {s}");

        private void Queue(AVPacket pkt, int poc, int pocDiff)
        {
            _fifo.Enqueue(new(pkt, poc, pocDiff, _gop));
            _pending += pocDiff;
        }

        public int Init(AVBSFContext c)
        {
            _c = c;
            _hevc = c.par_in.codec_id == (int)CodecId.Hevc;
            _fifoSize = _hevc ? 32 : 64;
            int err = ff_cbs_init(ref _cbc, c.par_in.codec_id, c);
            if (err < 0) return err;
            if (!_hevc)
            {
                _cbc.decompose_unit_types = PU32.Of([H264_NAL_SPS, H264_NAL_PPS, H264_NAL_IDR_SLICE, H264_NAL_SLICE]);
                _cbc.nb_decompose_unit_types = 4;
            }
            Reset();
            if (c.par_in.extradata_size == 0) return 0;
            if (ff_cbs_read_extradata(_cbc, _au, c.par_in) < 0) Say(LogLevel.Warning, "Failed to parse extradata.");
            ff_cbs_fragment_reset(_au);
            return 0;
        }

        private void Reset()
        {
            _highestPoc = int.MinValue;
            if (_hevc)
            {
                (_hevcGop, _pocTid0, _nbFrame) = (-1, 0, -_c.par_in.video_delay);
                return;
            }
            _pocLsb = _pocMsb = _deltaPocBottom = _deltaPoc0 = _deltaPoc1 = _frameNum = _prevPocMsb = _prevPocLsb = _frameNumOffset = _prevFrameNumOffset = _prevFrameNum = 0;
            _frameMbsOnly = false;
            _nbFrame = -(_c.par_in.video_delay << 1);
            _lastPoc = int.MinValue;
        }

        public void Flush()
        {
            if (_cbc is null) return;
            Reset();
            (_eof, _gop, _pending) = (false, 0, 0);
            while (_fifo.TryDequeue(out var f))
            {
                var dropped = f.Packet;
                av_packet_free(ref dropped);
            }
            while (_nodes.Count > 0) RemoveAt(_nodes.Count - 1);
            ff_cbs_fragment_reset(_au);
            ff_cbs_flush(_cbc);
        }

        public void Close()
        {
            Flush();
            ff_cbs_fragment_free(_au);
            ff_cbs_close(ref _cbc);
        }

        // ---- H.264 ----
        private static bool MmcoReset(H264RawSliceHeader h)
        {
            if (h.nal_unit_header.nal_ref_idc == 0 || h.adaptive_ref_pic_marking_mode_flag == 0) return false;
            for (int i = 0; i < H264_MAX_MMCO_COUNT; i++)
            {
                int op = h.mmco[i].memory_management_control_operation;
                if (op == 0) return false;
                if (op == 5) return true;
            }
            return false;
        }

        private int InitPoc(H264RawSPS sps, int refIdc, out int f0, out int f1, out int poc)
        {
            int maxFrameNum = 1 << (sps.log2_max_frame_num_minus4 + 4);
            long p0, p1;
            f0 = f1 = poc = int.MaxValue;
            _frameNumOffset = _prevFrameNumOffset;
            if (_frameNum < _prevFrameNum) _frameNumOffset += maxFrameNum;
            if (sps.pic_order_cnt_type == 0)
            {
                int max = 1 << (sps.log2_max_pic_order_cnt_lsb_minus4 + 4);
                if (_prevPocLsb < 0) _prevPocLsb = _pocLsb;
                if (_pocLsb < _prevPocLsb && _prevPocLsb - _pocLsb >= max / 2) _pocMsb = _prevPocMsb + max;
                else if (_pocLsb > _prevPocLsb && _prevPocLsb - _pocLsb < -max / 2) _pocMsb = _prevPocMsb - max;
                else _pocMsb = _prevPocMsb;
                p0 = p1 = _pocMsb + _pocLsb;
                if (_structure == 3) p1 += _deltaPocBottom;
            }
            else if (sps.pic_order_cnt_type == 1)
            {
                int cycle = sps.num_ref_frames_in_pic_order_cnt_cycle, abs = cycle != 0 ? _frameNumOffset + _frameNum : 0;
                if (refIdc == 0 && abs > 0) abs--;
                long delta = 0, expected = 0;
                for (int i = 0; i < cycle; i++) delta += sps.offset_for_ref_frame[i];
                if (abs > 0)
                {
                    expected = (abs - 1) / cycle * delta;
                    for (int i = 0; i <= (abs - 1) % cycle; i++) expected += sps.offset_for_ref_frame[i];
                }
                if (refIdc == 0) expected += sps.offset_for_non_ref_pic;
                p0 = expected + _deltaPoc0;
                p1 = p0 + sps.offset_for_top_to_bottom_field;
                if (_structure == 3) p1 += _deltaPoc1;
            }
            else
            {
                int x = 2 * (_frameNumOffset + _frameNum);
                if (refIdc == 0) x--;
                p0 = p1 = x;
            }
            if (p0 != (int)p0 || p1 != (int)p1) return AVERROR_INVALIDDATA;
            if (_structure != 2) f0 = (int)p0;
            if (_structure != 1) f1 = (int)p1;
            poc = Math.Min(f0, f1);
            return 0;
        }

        private void QueueH264(AVPacket pkt, int poc, ref bool queued)
        {
            int pocDiff = _structure == 3 ? 2 : 1;
            if (_frameMbsOnly && _pocDiff != 0) pocDiff = Math.Min(pocDiff, _pocDiff);
            if (poc < 0)
            {
                DecreasePocs(pocDiff);
                _nbFrame -= pocDiff;
            }
            if (_nbFrame > _highestPoc) // POC reset
            {
                _nbFrame = 0;
                _gop = (_gop + 1) % _fifoSize;
                _highestPoc = _lastPoc;
            }
            Insert(pkt.dts, pkt.duration, _nbFrame, pocDiff, _gop);
            _nbFrame += pocDiff;
            if (queued) return;
            Queue(pkt, poc, pocDiff);
            queued = true;
        }

        private int FilterH264()
        {
            AVPacket pkt = null;
            int ret = ff_bsf_get_packet(_c, ref pkt);
            if (ret < 0) return ret;
            bool queued = false;
            ret = ReadH264(pkt, ref queued);
            ff_cbs_fragment_reset(_au);
            if (!queued) av_packet_free(ref pkt);
            return ret;
        }

        private int ReadH264(AVPacket pkt, ref bool queued)
        {
            int number = int.MinValue, pictures = 0;
            int ret = ff_cbs_read_packet(_cbc, _au, pkt);
            if (ret < 0)
            {
                Say(LogLevel.Warning, "Failed to parse access unit.");
                return ret;
            }
            for (int i = 0; i < _au.nb_units; i++)
            {
                var unit = _au.units[i];
                if (unit.type == H264_NAL_IDR_SLICE) _prevFrameNum = _prevFrameNumOffset = _prevPocMsb = _prevPocLsb = 0;
                else if (unit.type != H264_NAL_SLICE) continue;
                var h = As<H264RawSlice>(unit.content).header;
                var sps = As<CodedBitstreamH264Context>(_cbc.priv_data).active_sps;
                if (sps is null)
                {
                    Say(LogLevel.Error, "No active SPS for a slice");
                    return AVERROR_INVALIDDATA;
                }
                int refIdc = h.nal_unit_header.nal_ref_idc;
                _frameMbsOnly = sps.frame_mbs_only_flag != 0;
                _structure = _frameMbsOnly || h.field_pic_flag == 0 ? 3 : h.field_pic_flag + h.bottom_field_flag;
                (_frameNum, _pocLsb, _deltaPocBottom) = (h.frame_num, h.pic_order_cnt_lsb, h.delta_pic_order_cnt_bottom);
                (_deltaPoc0, _deltaPoc1) = (h.delta_pic_order_cnt[0], h.delta_pic_order_cnt[1]);
                ret = InitPoc(sps, refIdc, out int f0, out _, out number);
                if (ret < 0)
                {
                    Say(LogLevel.Error, "ff_h264_init_poc() failure");
                    return ret;
                }
                bool reset = MmcoReset(h);
                (_prevFrameNum, _prevFrameNumOffset) = reset ? (0, 0) : (_frameNum, _frameNumOffset);
                if (refIdc != 0)
                {
                    _prevPocMsb = reset ? 0 : _pocMsb;
                    _prevPocLsb = !reset ? _pocLsb : _structure == 2 ? 0 : f0;
                }
                if (number == _lastPoc) continue;
                if (++pictures > 2)
                {
                    Say(LogLevel.Error, "More than two pictures in a packet");
                    return AVERROR_INVALIDDATA;
                }
                if (_lastPoc != int.MinValue)
                {
                    long diff = Math.Abs(_lastPoc - (long)number);
                    if (number < 0 && _lastPoc == 0) _pocDiff = 0;
                    else if (Math.Abs((long)number) < _pocDiff)
                    {
                        diff = Math.Abs((long)number);
                        _pocDiff = 0;
                    }
                    if ((_pocDiff == 0 || _pocDiff > diff) && diff <= int.MaxValue)
                    {
                        _pocDiff = (int)diff;
                        if (_pocDiff == 1 && _frameMbsOnly)
                        {
                            DecreasePocs(1);
                            _nbFrame -= 2;
                        }
                    }
                }
                _lastPoc = number;
                _highestPoc = Math.Max(_highestPoc, number);
                QueueH264(pkt, number, ref queued);
            }
            if (number != int.MinValue) return 0;
            Say(LogLevel.Error, "No slices in access unit");
            return AVERROR_INVALIDDATA;
        }

        // ---- HEVC ----
        private int QueueHevc(AVPacket pkt, int poc)
        {
            if (_hevcGop == -1)
            {
                var vps = As<CodedBitstreamH265Context>(_cbc.priv_data).active_vps;
                if (vps is null) return AVERROR_INVALIDDATA;
                int latency = vps.vps_max_num_reorder_pics[0];
                if (vps.vps_max_latency_increase_plus1[0] != 0) latency += (int)vps.vps_max_latency_increase_plus1[0] - 1;
                _nbFrame = poc - latency;
                _hevcGop = _gop;
            }
            _highestPoc = Math.Max(_highestPoc, poc);
            if (_nbFrame > _highestPoc)
            {
                _nbFrame = 0;
                _gop = (_gop + 1) % _fifoSize;
                _highestPoc = poc;
            }
            if (poc < _nbFrame && _hevcGop == _gop)
            {
                int dec = _nbFrame - poc;
                _nbFrame -= dec;
                _rekey.Clear();
                foreach (var n in _nodes) if (n.Gop == _gop) _rekey.Add(n);
                foreach (var n in _rekey) // ascending, so a node that could collide has moved already
                {
                    _nodes.RemoveAt(Find(n.Poc, n.Gop));
                    n.Poc -= dec;
                    int at = Find(n.Poc, n.Gop);
                    if (at < 0) _nodes.Insert(~at, n);
                    else { _free.Push(_nodes[at]); _nodes[at] = n; }
                }
            }
            Insert(pkt.dts, pkt.duration, _nbFrame++, 1, _gop);
            Queue(pkt, poc, 1);
            return 0;
        }

        private int FilterHevc()
        {
            AVPacket pkt = null;
            int ret = ff_bsf_get_packet(_c, ref pkt);
            if (ret < 0) return ret;
            ret = ReadHevc(pkt);
            ff_cbs_fragment_reset(_au);
            if (ret < 0) av_packet_free(ref pkt);
            return ret;
        }

        private int ReadHevc(AVPacket pkt)
        {
            int ret = ff_cbs_read_packet(_cbc, _au, pkt);
            if (ret < 0)
            {
                Say(LogLevel.Warning, "Failed to parse access unit.");
                return ret;
            }
            for (int i = 0; i < _au.nb_units; i++)
            {
                int type = (int)_au.units[i].type;
                if (!(type <= HEVC_NAL_RASL_R || type is >= HEVC_NAL_BLA_W_LP and <= HEVC_NAL_CRA_NUT)) continue;
                var slice = As<H265RawSlice>(_au.units[i].content).header;
                if (slice.first_slice_segment_in_pic_flag == 0) continue;
                var sps = As<CodedBitstreamH265Context>(_cbc.priv_data).active_sps;
                if (sps is null)
                {
                    Say(LogLevel.Error, "No active SPS for a slice");
                    return AVERROR_INVALIDDATA;
                }
                int poc = 0;
                if (type is HEVC_NAL_IDR_W_RADL or HEVC_NAL_IDR_N_LP) _hevcGop = (_hevcGop + 1) % _fifoSize;
                else
                {
                    int max = 1 << (sps.log2_max_pic_order_cnt_lsb_minus4 + 4), lsb = slice.slice_pic_order_cnt_lsb, prev = _pocTid0 % max, msb = _pocTid0 - prev;
                    if (lsb < prev && prev - lsb >= max / 2) msb += max;
                    else if (lsb > prev && lsb - prev > max / 2) msb -= max;
                    if (type is HEVC_NAL_BLA_W_LP or HEVC_NAL_BLA_W_RADL or HEVC_NAL_BLA_N_LP) msb = 0;
                    poc = msb + lsb;
                }
                if (slice.nal_unit_header.nuh_temporal_id_plus1 == 1 && type is not (HEVC_NAL_TRAIL_N or HEVC_NAL_TSA_N or HEVC_NAL_STSA_N
                    or HEVC_NAL_RADL_N or HEVC_NAL_RASL_N or HEVC_NAL_RADL_R or HEVC_NAL_RASL_R)) _pocTid0 = poc;
                return QueueHevc(pkt, poc);
            }
            Say(LogLevel.Error, "No slices in access unit");
            return AVERROR_INVALIDDATA;
        }

        // ---- core ----
        public int Filter(AVPacket pkt)
        {
            while (!_eof && _fifo.Count < _fifoSize)
            {
                int ret = _hevc ? FilterHevc() : FilterH264();
                if (ret >= 0) continue;
                if (ret != AVERROR_EOF) return ret;
                _eof = true;
            }
            if (!_fifo.TryDequeue(out var f)) return AVERROR_EOF;
            _pending -= f.PocDiff;
            av_packet_move_ref(pkt, f.Packet);
            var taken = f.Packet;
            av_packet_free(ref taken);

            int at = Find(f.Poc, f.Gop);
            if (at < 0)
            {
                int next = ~at;
                at = next < _nodes.Count && _nodes[next].Poc == f.Poc ? next : next > 0 && _nodes[next - 1].Poc == f.Poc ? next - 1 : -1;
            }
            if (at >= 0)
            {
                long dts = pkt.pts = _nodes[at].Dts;
                if (!_eof)
                {
                    int poc = f.Poc + 1;
                    for (int left = f.PocDiff; left > 0; left--, poc++)
                    {
                        if (at < 0 || _nodes[at].Dts != dts) continue;
                        if (dts != long.MinValue) dts += _nodes[at].Duration / f.PocDiff; // the offset of the second field
                        RemoveAt(at);
                        at = Find(poc, f.Gop);
                    }
                }
            }
            else if (_eof && f.Poc > int.MinValue && (at = Find(f.Poc - 1, f.Gop)) >= 0)
            {
                pkt.pts = _nodes[at].Dts;
                if (pkt.pts != long.MinValue) pkt.pts += _nodes[at].Duration;
                Insert(pkt.pts, pkt.duration, f.Poc, f.PocDiff, f.Gop);
            }
            else Say(LogLevel.Warning, $"No timestamp for POC {f.Poc} in tree");

            while (!_eof && _nodes.Count > _pending + 2 * MaxDamagedFrames)
            {
                int stale = 0;
                for (int i = 1; i < _nodes.Count; i++) if (_nodes[i].Serial < _nodes[stale].Serial) stale = i;
                Say(LogLevel.Warning, $"Evicting unconsumed POC {_nodes[stale].Poc}, GOP {_nodes[stale].Gop}");
                RemoveAt(stale);
            }
            return 0;
        }
    }
}
