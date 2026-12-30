using Vortice.Direct3D11;

namespace OhiBoard.Rendering.Direct3D11;

/// <summary>
/// Non-blocking 3-frame deferred D3D11 Timestamp Query ring.
/// Measures true GPU frame work time in milliseconds with ZERO CPU stalls (AsyncGetDataFlags.DoNotFlush).
/// </summary>
internal sealed class GpuTimestampProfiler : IDisposable
{
    private const int RingSize = 4;

    private readonly ID3D11Query?[] _disjoint = new ID3D11Query?[RingSize];
    private readonly ID3D11Query?[] _start = new ID3D11Query?[RingSize];
    private readonly ID3D11Query?[] _end = new ID3D11Query?[RingSize];
    private readonly bool[] _inFlight = new bool[RingSize];
    private int _writeIdx;
    private bool _disposed;

    public double LastGpuWorkMs { get; private set; }

    public GpuTimestampProfiler(ID3D11Device device)
    {
        for (int i = 0; i < RingSize; i++)
        {
            _disjoint[i] = device.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint));
            _start[i] = device.CreateQuery(new QueryDescription(QueryType.Timestamp));
            _end[i] = device.CreateQuery(new QueryDescription(QueryType.Timestamp));
        }
    }

    public void BeginFrame(ID3D11DeviceContext ctx)
    {
        if (_disposed) return;

        // Read back the oldest slot (3 frames ago) without flushing or blocking
        int readIdx = (_writeIdx + 1) % RingSize;
        if (_inFlight[readIdx] && _disjoint[readIdx] != null && _start[readIdx] != null && _end[readIdx] != null)
        {
            if (ctx.GetData(_disjoint[readIdx]!, AsyncGetDataFlags.DoNotFlush, out QueryDataTimestampDisjoint disj)
                && ctx.GetData(_start[readIdx]!, AsyncGetDataFlags.DoNotFlush, out ulong t0)
                && ctx.GetData(_end[readIdx]!, AsyncGetDataFlags.DoNotFlush, out ulong t1))
            {
                _inFlight[readIdx] = false;
                if (!disj.Disjoint && disj.Frequency > 0 && t1 >= t0)
                {
                    LastGpuWorkMs = (t1 - t0) * 1000.0 / disj.Frequency;
                }
            }
        }

        if (_disjoint[_writeIdx] != null && _start[_writeIdx] != null)
        {
            ctx.Begin(_disjoint[_writeIdx]!);
            ctx.End(_start[_writeIdx]!);
        }
    }

    public void EndFrame(ID3D11DeviceContext ctx)
    {
        if (_disposed) return;
        if (_disjoint[_writeIdx] != null && _end[_writeIdx] != null)
        {
            ctx.End(_end[_writeIdx]!);
            ctx.End(_disjoint[_writeIdx]!);
            _inFlight[_writeIdx] = true;
            _writeIdx = (_writeIdx + 1) % RingSize;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < RingSize; i++)
        {
            _disjoint[i]?.Dispose();
            _start[i]?.Dispose();
            _end[i]?.Dispose();
            _disjoint[i] = null;
            _start[i] = null;
            _end[i] = null;
        }
    }
}
