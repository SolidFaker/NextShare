using NextShare.Core.Protocol;

namespace NextShare.Core.Networking;

/// <summary>
/// 一次文件传输的参数。刻意不设大小上限：读取方是按块拉取的，
/// 内存占用只与块大小有关，与文件多大无关；唯一的边界是磁盘容量。
/// </summary>
public sealed record FileTransferLimits
{
    // 文件夹会展开成很多文件，上限放宽到能容纳常见目录。
    public int MaxFiles { get; init; } = 2048;

    /// <summary>单帧原始字节数。base64 后会膨胀约 33%，24 KiB 仍远低于 64 KiB 的帧上限。</summary>
    public int ChunkBytes { get; init; } = 24 * 1024;
}

public sealed record FileTransferFile(string Name, long Size);

/// <summary>对端声明了一组可取的文件；此时没有任何数据在传。</summary>
public sealed record FileAnnouncement(uint TransferId, IReadOnlyList<FileTransferFile> Files);

public sealed class FileTransferException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// 文件发送端：先发 fileOffer 声明清单，再按块发 fileChunk，最后 fileDone。
/// 每块都 await 一次发送，写锁在块之间释放，键鼠帧因此可以插进来而不被饿死。
/// </summary>
public sealed class FileTransferSender(Func<string, object, Task> send, FileTransferLimits? limits = null)
{
    private readonly FileTransferLimits limits = limits ?? new FileTransferLimits();

    public async Task SendAsync(uint transferId, IReadOnlyList<string> paths,
        Action<long, long>? progress = null, CancellationToken cancellationToken = default,
        bool announce = true)
    {
        if (paths.Count == 0)
        {
            throw new FileTransferException("empty_transfer");
        }

        if (paths.Count > limits.MaxFiles)
        {
            throw new FileTransferException("too_many_files");
        }

        var sources = new List<(string Path, string Name, long Size)>();
        long totalBytes = 0;        foreach (string path in paths)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new FileTransferException("file_missing");
            }

            totalBytes += info.Length;
            sources.Add((info.FullName, info.Name, info.Length));
        }

        // 响应 fileRequest 时不能再发一遍声明：对端会把它当成"又有新文件可粘贴"，
        // 从而重建虚拟剪贴板——正在进行的粘贴会被中途清空，多文件时必然失败。
        if (announce)
        {
            await send(ProtocolMessageTypes.FileOffer, new
            {
                transferId,
                files = sources.Select(source => new { name = source.Name, size = source.Size }).ToArray()
            }).ConfigureAwait(false);
        }

        byte[] buffer = new byte[limits.ChunkBytes];
        long sentBytes = 0;
        for (int fileIndex = 0; fileIndex < sources.Count; fileIndex++)
        {
            (string path, _, long size) = sources[fileIndex];
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                limits.ChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);

            long offset = 0;
            while (offset < size)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await stream.ReadAsync(buffer.AsMemory(0, limits.ChunkBytes), cancellationToken)
                    .ConfigureAwait(false);
                if (read <= 0)
                {
                    // 文件在传输过程中被截短：明确失败，免得对端收到半截文件还当成功。
                    throw new FileTransferException("file_changed_while_reading");
                }

                await send(ProtocolMessageTypes.FileChunk, new
                {
                    transferId,
                    fileIndex,
                    offset,
                    data = Convert.ToBase64String(buffer, 0, read)
                }).ConfigureAwait(false);

                offset += read;
                sentBytes += read;
                progress?.Invoke(sentBytes, totalBytes);
            }
        }

        await send(ProtocolMessageTypes.FileDone, new { transferId }).ConfigureAwait(false);
    }
}

/// <summary>
/// 文件接收端：落到 <c>root/&lt;transferId&gt;/</c> 下。
/// 严格校验 offset 连续性，任何偏差都当作传输失败并清理，不留下半截文件。
/// </summary>
public sealed class FileTransferReceiver(string rootDirectory, FileTransferLimits? limits = null) : IDisposable
{
    private readonly FileTransferLimits limits = limits ?? new FileTransferLimits();
    private readonly Dictionary<uint, IncomingTransfer> active = [];

    /// <summary>该传输是否正在进行中（供忽略重复声明）。</summary>
    public bool IsActive(uint transferId)
    {
        return active.ContainsKey(transferId);
    }

    /// <summary>
    /// 尝试删除某次传输的暂存目录。文件读完即被 DeleteOnClose 删除，
    /// 目录空了就能删掉；还有其他文件正在被读时删除失败，忽略即可。
    /// </summary>
    public void TryCleanupDirectory(uint transferId)
    {
        TryDeleteDirectory(Path.Combine(rootDirectory, transferId.ToString()));
    }

    /// <summary>某次传输里某个文件的最终落地路径；供按需读取的流定位文件。</summary>
    public string PathFor(uint transferId, string name)
    {
        return Path.Combine(rootDirectory, transferId.ToString(), SanitizeName(name));
    }

    private sealed class IncomingTransfer
    {
        public required string Directory { get; init; }
        public required List<FileTransferFile> Files { get; init; }
        public required List<FileStream> Streams { get; init; }
        public required long[] Written { get; init; }
    }

    /// <summary>登记一次传输并创建目标目录；清单本身非法时抛 <see cref="FileTransferException"/>。</summary>
    public void Accept(uint transferId, IReadOnlyList<FileTransferFile> files)
    {
        if (files.Count == 0 || files.Count > limits.MaxFiles)
        {
            throw new FileTransferException("invalid_file_list");
        }

        foreach (FileTransferFile file in files)
        {
            if (file.Size < 0)
            {
                throw new FileTransferException("invalid_file_size");
            }

        }

        Abort(transferId, "superseded");

        string directory = Path.Combine(rootDirectory, transferId.ToString());
        Directory.CreateDirectory(directory);
        var streams = new List<FileStream>(files.Count);
        try
        {
            foreach (FileTransferFile file in files)
            {
                // FileShare.Read：允许虚拟剪贴板的读取流边写边读。
                // FileShare.Delete：允许读取流用 DeleteOnClose 把这份暂存文件在读完时自动删掉。
                streams.Add(new FileStream(Path.Combine(directory, SanitizeName(file.Name)),
                    FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete,
                    limits.ChunkBytes, FileOptions.Asynchronous));
            }
        }
        catch
        {
            foreach (FileStream stream in streams)
            {
                stream.Dispose();
            }

            throw;
        }

        active[transferId] = new IncomingTransfer
        {
            Directory = directory,
            Files = [.. files],
            Streams = streams,
            Written = new long[files.Count]
        };
    }

    /// <summary>
    /// 追加一块数据。刻意做成同步：接收侧的帧是按序在同一个读泵线程上处理的，
    /// 异步写入会让相邻两块乱序落盘。24 KiB 的写入开销可忽略。
    /// </summary>
    public void Append(uint transferId, int fileIndex, long offset, string base64)
    {
        if (!active.TryGetValue(transferId, out IncomingTransfer? transfer))
        {
            throw new FileTransferException("unknown_transfer");
        }

        if (fileIndex < 0 || fileIndex >= transfer.Streams.Count)
        {
            throw new FileTransferException("invalid_file_index");
        }

        if (offset != transfer.Written[fileIndex])
        {
            throw new FileTransferException("invalid_offset");
        }

        byte[] chunk;
        try
        {
            chunk = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new FileTransferException("invalid_chunk");
        }

        if (chunk.Length == 0 || chunk.Length > limits.ChunkBytes)
        {
            throw new FileTransferException("invalid_chunk_size");
        }

        // 以清单里声明的大小封顶：对端若无限灌数据，不能让它把磁盘撑爆。
        if (offset + chunk.Length > transfer.Files[fileIndex].Size)
        {
            throw new FileTransferException("size_overflow");
        }

        transfer.Streams[fileIndex].Write(chunk);
        transfer.Written[fileIndex] += chunk.Length;
    }

    /// <summary>收尾：校验长度、关闭句柄并返回落地路径。</summary>
    public IReadOnlyList<string> Complete(uint transferId)
    {
        if (!active.Remove(transferId, out IncomingTransfer? transfer))
        {
            throw new FileTransferException("unknown_transfer");
        }

        var paths = new List<string>(transfer.Files.Count);
        try
        {
            for (int index = 0; index < transfer.Files.Count; index++)
            {
                transfer.Streams[index].Flush();
                transfer.Streams[index].Dispose();
                if (transfer.Written[index] != transfer.Files[index].Size)
                {
                    throw new FileTransferException("size_mismatch");
                }

                paths.Add(Path.Combine(transfer.Directory, SanitizeName(transfer.Files[index].Name)));
            }
        }
        catch
        {
            foreach (FileStream stream in transfer.Streams)
            {
                stream.Dispose();
            }

            TryDeleteDirectory(transfer.Directory);
            throw;
        }

        return paths;
    }

    public void Abort(uint transferId, string reason)
    {
        if (!active.Remove(transferId, out IncomingTransfer? transfer))
        {
            return;
        }

        foreach (FileStream stream in transfer.Streams)
        {
            stream.Dispose();
        }

        TryDeleteDirectory(transfer.Directory);
    }

    public void Dispose()
    {
        AbortAll();
    }

    /// <summary>会话断开时清掉所有未完成的传输，避免留下半截文件。</summary>
    public void AbortAll()
    {
        foreach (uint transferId in active.Keys.ToArray())
        {
            Abort(transferId, "aborted");
        }
    }

    /// <summary>只保留文件名，剔除路径分隔符与控制字符，避免写到目标目录之外。</summary>
    public static string SanitizeName(string name)
    {
        string candidate = Path.GetFileName(name);
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            candidate = candidate.Replace(invalid, '_');
        }

        candidate = candidate.Trim();
        if (candidate.Length == 0 || candidate is "." or "..")
        {
            return "file";
        }

        return candidate.Length > 128 ? candidate[..128] : candidate;
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
