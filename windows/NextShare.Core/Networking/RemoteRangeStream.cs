using System.Diagnostics;

namespace NextShare.Core.Networking;

/// <summary>
/// 按需拉取的读取流：每次只向对端要一块，内存占用与文件大小无关。
///
/// 窗口是**自适应**的：按每个范围请求的往返时延调整在途块数。
/// 链路开始排队（RTT 上升）就缩小窗口，把队列压短，鼠标等交互帧才有机会插进来；
/// 链路空闲就放大窗口，把带宽用满。固定窗口在两者之间必然顾此失彼。
/// </summary>
public sealed class RemoteRangeStream : Stream
{
    /// <summary>
    /// 单块大小。刻意取小：一块占用空口的时间就是交互帧的最坏等待，
    /// 64 KiB 在 100 Mbps 上约 5 ms，256 KiB 会到 20 ms 以上，手感差别明显。
    /// </summary>
    public const int ChunkBytes = 64 * 1024;

    /// <summary>窗口下界：太小会把带宽浪费在往返上。</summary>
    public const int MinWindow = 4;

    /// <summary>窗口上界：4 × 64 KiB × 16 = 4 MiB 在途，足够打满千兆。</summary>
    public const int MaxWindow = 16;

    public const int InitialWindow = 8;

    private const double HighRttMs = 80;
    private const double LowRttMs = 20;

    private readonly long size;
    private readonly Func<long, int, Task<ReadOnlyMemory<byte>>> readRange;
    /// <summary>返回 true 表示用户正在操作鼠标/键盘：此时把窗口压到最小，优先保证输入延迟。</summary>
    private readonly Func<bool>? inputActive;
    private readonly Queue<Pending> inFlight = new();
    private ReadOnlyMemory<byte> block = ReadOnlyMemory<byte>.Empty;
    private int blockOffset;
    private long nextOffset;
    private bool eof;
    private int window = InitialWindow;
    private double averageRttMs;

    private readonly record struct Pending(long StartedTicks, Task<ReadOnlyMemory<byte>> Task);

    /// <param name="size">文件声明的总长度。</param>
    /// <param name="readRange">(offset, length) => 该范围的数据；返回空数组表示已到末尾。</param>
    public RemoteRangeStream(long size, Func<long, int, Task<ReadOnlyMemory<byte>>> readRange,
        Func<bool>? inputActive = null)
    {
        this.size = size;
        this.readRange = readRange;
        this.inputActive = inputActive;
    }

    /// <summary>当前窗口大小，供诊断与测试观察。</summary>
    public int Window => window;

    /// <summary>往返时延的滑动平均（毫秒）。</summary>
    public double AverageRttMs => averageRttMs;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => size;

    public override long Position
    {
        get => nextOffset - (block.Length - blockOffset);
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> destination)
    {
        while (true)
        {
            if (blockOffset < block.Length)
            {
                int take = Math.Min(destination.Length, block.Length - blockOffset);
                block.Span.Slice(blockOffset, take).CopyTo(destination);
                blockOffset += take;
                Prefetch();
                return take;
            }

            if (!Fill())
            {
                return 0;
            }
        }
    }

    /// <summary>取下一块；返回 false 表示到达末尾。</summary>
    private bool Fill()
    {
        if (inFlight.Count == 0)
        {
            if (eof || nextOffset >= size)
            {
                return false;
            }

            Prefetch();
        }

        while (inFlight.Count > 0)
        {
            Pending pending = inFlight.Dequeue();
            ReadOnlyMemory<byte> data = pending.Task.GetAwaiter().GetResult();
            ObserveRoundTrip(pending.StartedTicks);
            Prefetch();

            if (data.Length == 0)
            {
                eof = true;
                continue;
            }

            block = data;
            blockOffset = 0;
            return true;
        }

        return false;
    }

    private void Prefetch()
    {
        // 用户正在操作时只保持 1 块在途：链路队列越短，交互帧越快能插进来。
        int effectiveWindow = inputActive?.Invoke() == true ? 1 : window;
        while (inFlight.Count < effectiveWindow && !eof && nextOffset < size)
        {
            int length = (int)Math.Min(ChunkBytes, size - nextOffset);
            long offset = nextOffset;
            nextOffset += length;
            inFlight.Enqueue(new Pending(Stopwatch.GetTimestamp(), readRange(offset, length)));
        }
    }

    /// <summary>用往返时延做拥塞信号：时延升说明链路在排队，缩窗口；降说明有余量，放大。</summary>
    private void ObserveRoundTrip(long startedTicks)
    {
        double elapsedMs = Stopwatch.GetElapsedTime(startedTicks).TotalMilliseconds;
        averageRttMs = averageRttMs == 0 ? elapsedMs : averageRttMs * 0.8 + elapsedMs * 0.2;

        if (averageRttMs > HighRttMs)
        {
            window = Math.Max(MinWindow, window - 1);
        }
        else if (averageRttMs < LowRttMs)
        {
            window = Math.Min(MaxWindow, window + 1);
        }
    }

    public override void Flush()
    {
    }

    /// <summary>
    /// 定位。读取方（资源管理器的粘贴引擎）可能先用 Stat 取长度、再 Seek 回到开头，
    /// 早先只记录位置却不移动数据源，一旦真的 Seek 就会从错误的位置继续读，
    /// 悄悄产出内容错位的文件。这里把在途块丢弃、把游标挪到目标位置，语义就正确了。
    /// </summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            SeekOrigin.End => size + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0)
        {
            throw new IOException("试图移动到文件开头之前。");
        }

        if (target != Position)
        {
            // 已发出的块用不上了：直接丢掉，重新按新位置预取。
            // 对端对迟到的范围请求会按超时清理，不会因此产生副作用。
            inFlight.Clear();
            block = ReadOnlyMemory<byte>.Empty;
            blockOffset = 0;
            nextOffset = target;
            eof = false;
        }

        return Position;
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
