using Recorder.Media;

namespace Recorder.Output;

/// <summary>Keeps the last N seconds of encoded packets in memory. Always starts at a video
/// keyframe so any snapshot is decodable from its first frame.</summary>
public sealed class ReplayBuffer
{
    private readonly object _gate = new();
    private readonly List<Packet> _packets = new(65536);
    private int _head;               // index of first live packet
    private long _bytes;
    private long _windowUs;
    private int _generation = -1;
    private long _newestVideoUs = long.MinValue;
    private long _floorUs = long.MinValue;     // with "reset after clip": nothing before this goes in a clip

    public ReplayBuffer(int seconds) { _windowUs = seconds * 1_000_000L; }

    public void SetWindow(int seconds) { lock (_gate) _windowUs = seconds * 1_000_000L; }

    public long Bytes { get { lock (_gate) return _bytes; } }

    public double SecondsBuffered
    {
        get
        {
            lock (_gate)
            {
                if (_packets.Count - _head < 2) return 0;
                long first = Math.Max(_packets[_head].TimeUs, _floorUs);
                return Math.Clamp((_packets[^1].TimeUs - first) / 1e6, 0, _windowUs / 1e6);
            }
        }
    }

    public long Floor { get { lock (_gate) return _floorUs; } }

    /// <summary>Start the next clip at this time instead of a full window back.</summary>
    public void SetFloor(long us) { lock (_gate) _floorUs = Math.Max(_floorUs, us); }
    public void ClearFloor() { lock (_gate) _floorUs = long.MinValue; }

    /// <summary>Every frame before this time has arrived. Trails real time by the encoder's queue.</summary>
    public long NewestVideoUs { get { lock (_gate) return _newestVideoUs; } }

    public void Add(Packet p)
    {
        lock (_gate)
        {
            if (p.Set.Generation != _generation)
            {
                ClearLocked();
                _generation = p.Set.Generation;
            }
            // Nothing before the first video keyframe is useful.
            if (_packets.Count == _head && !(p.IsVideo && p.Key)) { p.Release(); return; }
            _packets.Add(p);
            _bytes += p.Size;
            if (p.IsVideo) _newestVideoUs = p.DtsUs;
            if (p.IsVideo && p.Key) Trim(p.TimeUs);
        }
    }

    // Drop whole GOPs while the next keyframe is still older than the window start. Keeps up to
    // one extra GOP so a clip can always start at or before the requested time.
    private void Trim(long newestUs)
    {
        long limit = newestUs - _windowUs - 1_500_000;
        while (true)
        {
            int nextKey = -1;
            for (int i = _head + 1; i < _packets.Count; i++)
                if (_packets[i].IsVideo && _packets[i].Key) { nextKey = i; break; }
            if (nextKey < 0 || _packets[nextKey].TimeUs > limit) break;
            for (int i = _head; i < nextKey; i++)
            {
                _bytes -= _packets[i].Size;
                _packets[i].Release();
                _packets[i] = null!;
            }
            _head = nextKey;
        }
        if (_head > 4096 && _head > _packets.Count / 2)
        {
            _packets.RemoveRange(0, _head);
            _head = 0;
        }
    }

    /// <summary>Packets covering [max(endUs - seconds, floorUs), endUs), starting at a video keyframe.
    /// <paramref name="startUs"/> is where playback should begin: the keyframe itself, or, when the
    /// floor cuts into a GOP, the exact floor time (earlier frames get hidden by an edit list).
    /// The caller owns one reference to each returned packet.</summary>
    public List<Packet> Snapshot(int seconds, long endUs, long floorUs, out long startUs)
    {
        lock (_gate)
        {
            var result = new List<Packet>();
            startUs = 0;
            if (_packets.Count == _head) return result;
            long windowStart = endUs - seconds * 1_000_000L;
            bool fromFloor = floorUs > windowStart;
            long startTarget = Math.Max(windowStart, floorUs);
            if (startTarget >= endUs) return result;

            int start = -1;
            for (int i = _head; i < _packets.Count; i++)
            {
                var p = _packets[i];
                if (!(p.IsVideo && p.Key)) continue;
                if (p.TimeUs <= startTarget || start < 0) start = i;
                if (p.TimeUs > startTarget) break;
            }
            if (start < 0) return result;
            long keyUs = _packets[start].TimeUs;
            startUs = keyUs;
            if (fromFloor && floorUs > keyUs)
            {
                // Start on the first frame at or after the floor, so the boundary frame that ended the
                // previous clip is never repeated (key presses don't land on frame boundaries).
                startUs = long.MaxValue;
                for (int i = start; i < _packets.Count; i++)
                    if (_packets[i].IsVideo && _packets[i].TimeUs >= floorUs) startUs = Math.Min(startUs, _packets[i].TimeUs);
                if (startUs == long.MaxValue) return result;
            }
            // The last frames before the end may be B-frames that need a later frame to decode, so
            // take everything up to the last one in decode order.
            int lastVideo = -1;
            for (int i = _packets.Count - 1; i >= start; i--)
                if (_packets[i].IsVideo && _packets[i].TimeUs < endUs) { lastVideo = i; break; }
            for (int i = start; i < _packets.Count; i++)
            {
                var p = _packets[i];
                if (p.IsVideo ? i > lastVideo : p.TimeUs >= endUs) continue;   // end at the key press
                if (!p.IsVideo && p.TimeUs < startUs) continue;     // audio starts exactly at the start
                result.Add(p.AddRef());
            }
            long playFrom = startUs;
            if (!result.Any(p => p.IsVideo && p.TimeUs >= playFrom)) { Packet.ReleaseAll(result); result.Clear(); }
            return result;
        }
    }

    public void Clear() { lock (_gate) ClearLocked(); }

    private void ClearLocked()
    {
        for (int i = _head; i < _packets.Count; i++) _packets[i]?.Release();
        _packets.Clear();
        _head = 0;
        _bytes = 0;
        _newestVideoUs = long.MinValue;
        _floorUs = long.MinValue;
    }
}
