using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace NextShare.Windows.Clipboard;

/// <summary>剪贴板里只放这个：文件名与大小，不含内容。</summary>
public sealed record VirtualFile(string Name, long Size);

/// <summary>
/// 用 Windows 原生的"虚拟文件"剪贴板格式承载远端文件：
/// 复制时只登记 CFSTR_FILEDESCRIPTORW（名字+大小），用户真正粘贴时，
/// 资源管理器会来要 CFSTR_FILECONTENTS 的 IStream，我们才在那一刻开始拉数据。
/// Outlook 附件、远程桌面剪贴板重定向用的都是这条路。
/// </summary>
public sealed class VirtualFileClipboard : IDisposable
{
    private const uint FdAttributes = 0x00000004;
    private const uint FdFileSize = 0x00000040;
    private const uint FdProgressUi = 0x00004000;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint DropEffectCopy = 0x00000001;

    private readonly VirtualFileDataObject dataObject;

    public VirtualFileClipboard(IReadOnlyList<VirtualFile> files, Func<int, Stream> openContents)
    {
        dataObject = new VirtualFileDataObject(files, openContents);
        int result = OleSetClipboard(dataObject);
        Marshal.ThrowExceptionForHR(result);
    }

    /// <summary>把剪贴板里的虚拟文件撤掉，避免进程退出后留下打不开的条目。</summary>
    public static void Clear()
    {
        try
        {
            OleSetClipboard(null);
        }
        catch (COMException)
        {
        }
    }

    public void Dispose()
    {
        Clear();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    public struct FileDescriptor
    {
        public uint Flags;
        public Guid Clsid;
        public int SizeX;
        public int SizeY;
        public int PointX;
        public int PointY;
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint SizeHigh;
        public uint SizeLow;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string FileName;
    }

    /// <summary>构造 FILEGROUPDESCRIPTORW：4 字节条目数 + N 个 592 字节描述符。</summary>
    public static byte[] BuildGroupDescriptor(IReadOnlyList<VirtualFile> files)
    {
        int stride = Marshal.SizeOf<FileDescriptor>();
        byte[] buffer = new byte[4 + files.Count * stride];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)files.Count);
        for (int index = 0; index < files.Count; index++)
        {
            VirtualFile file = files[index];
            var descriptor = new FileDescriptor
            {
                Flags = FdAttributes | FdFileSize | FdProgressUi,
                FileAttributes = FileAttributeNormal,
                FileName = file.Name,
                SizeHigh = (uint)(file.Size >> 32),
                SizeLow = (uint)(file.Size & 0xFFFFFFFF)
            };
            IntPtr temp = Marshal.AllocHGlobal(stride);
            try
            {
                Marshal.StructureToPtr(descriptor, temp, fDeleteOld: false);
                Marshal.Copy(temp, buffer, 4 + index * stride, stride);
            }
            finally
            {
                Marshal.FreeHGlobal(temp);
            }
        }

        return buffer;
    }

    [DllImport("ole32.dll")]
    private static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] ComDataObject? dataObject);
}

/// <summary>提供 FileGroupDescriptorW / FileContents / PreferredDropEffect 三种格式的 IDataObject。</summary>
[ComVisible(true)]
public sealed class VirtualFileDataObject : ComDataObject
{
    public static readonly short FormatFileGroupDescriptor = (short)RegisterClipboardFormat("FileGroupDescriptorW");
    public static readonly short FormatFileContents = (short)RegisterClipboardFormat("FileContents");
    public static readonly short FormatPreferredDropEffect = (short)RegisterClipboardFormat("Preferred DropEffect");

    private static readonly short[] Formats =
        [FormatFileGroupDescriptor, FormatFileContents, FormatPreferredDropEffect];

    private readonly IReadOnlyList<VirtualFile> files;
    private readonly Func<int, Stream> openContents;

    public VirtualFileDataObject(IReadOnlyList<VirtualFile> files, Func<int, Stream> openContents)
    {
        this.files = files;
        this.openContents = openContents;
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        if (format.cfFormat == FormatFileGroupDescriptor)
        {
            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = AllocHGlobal(VirtualFileClipboard.BuildGroupDescriptor(files));
            return;
        }

        if (format.cfFormat == FormatFileContents && format.lindex >= 0)
        {
            medium.tymed = TYMED.TYMED_ISTREAM;
            var stream = new RemoteFileStream(openContents(format.lindex), files[format.lindex].Size);
            medium.unionmember = Marshal.GetComInterfaceForObject(stream, typeof(IStream));
            return;
        }

        if (format.cfFormat == FormatPreferredDropEffect)
        {
            byte[] effect = BitConverter.GetBytes(1u);
            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = AllocHGlobal(effect);
            return;
        }

        Marshal.ThrowExceptionForHR(unchecked((int)0x80040064)); // DV_E_FORMATETC
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
    {
        Marshal.ThrowExceptionForHR(unchecked((int)0x80040064));
    }

    public int QueryGetData(ref FORMATETC format)
    {
        if (Array.IndexOf(Formats, format.cfFormat) < 0)
        {
            return unchecked((int)0x80040064);
        }

        if (format.cfFormat == FormatFileContents && (format.lindex < 0 || format.lindex >= files.Count))
        {
            return unchecked((int)0x80040064);
        }

        return 0; // S_OK
    }

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        return 0;
    }

    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
    {
        Marshal.ThrowExceptionForHR(unchecked((int)0x80040064));
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET)
        {
            Marshal.ThrowExceptionForHR(unchecked((int)0x80040064));
        }

        var entries = new List<FORMATETC>();
        foreach (short format in Formats)
        {
            entries.Add(new FORMATETC
            {
                cfFormat = format,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                ptd = IntPtr.Zero,
                tymed = format == FormatFileContents ? TYMED.TYMED_ISTREAM : TYMED.TYMED_HGLOBAL
            });
        }

        return new FormatEnumerator(entries);
    }

    public int DAdvise(ref FORMATETC format, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        connection = 0;
        return unchecked((int)0x80040003);
    }

    public void DUnadvise(int connection) => Marshal.ThrowExceptionForHR(unchecked((int)0x80040003));

    public int EnumDAdvise(out IEnumSTATDATA? enumAdvise)
    {
        enumAdvise = null;
        return unchecked((int)0x80040003);
    }

    private static IntPtr AllocHGlobal(byte[] data)
    {
        IntPtr pointer = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, pointer, data.Length);
        return pointer;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string format);
}

/// <summary>最小的 IEnumFORMATETC 实现，供粘贴方枚举可用格式。</summary>
internal sealed class FormatEnumerator : IEnumFORMATETC
{
    private readonly IReadOnlyList<FORMATETC> entries;
    private int index;

    internal FormatEnumerator(IReadOnlyList<FORMATETC> entries)
    {
        this.entries = entries;
    }

    public int Next(int count, FORMATETC[] formats, int[] fetched)
    {
        int written = 0;
        while (written < count && index < entries.Count)
        {
            if (formats.Length > written)
            {
                formats[written] = entries[index];
            }

            index++;
            written++;
        }

        if (fetched is not null && fetched.Length > 0)
        {
            fetched[0] = written;
        }
        return written == count ? 0 : 1; // S_FALSE：没有更多了
    }

    public int Skip(int count)
    {
        index = Math.Min(entries.Count, index + count);
        return index < entries.Count ? 0 : 1;
    }

    public int Reset()
    {
        index = 0;
        return 0;
    }

    public void Clone(out IEnumFORMATETC newEnum)
    {
        newEnum = new FormatEnumerator(entries) { index = index };
    }
}

/// <summary>
/// 把按需拉取的远端数据包装成 COM IStream。
/// 第一次 Read 时才去请求对端，因此"复制"阶段完全没有数据传输。
/// </summary>
[ComVisible(true)]
internal sealed class RemoteFileStream : IStream
{
    private readonly Stream source;
    private readonly long length;
    private long position;

    internal RemoteFileStream(Stream source, long length)
    {
        this.source = source;
        this.length = length;
    }

    public void Read(byte[] pv, int cb, IntPtr pcbRead)
    {
        int read;
        try
        {
            read = source.Read(pv, 0, cb);
        }
        catch (IOException)
        {
            read = 0;
        }

        if (pcbRead != IntPtr.Zero)
        {
            Marshal.WriteInt32(pcbRead, read);
        }

        position += read;
    }

    public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
    {
        // Explorer 只会顺序读，不提供随机定位；记录下来只为满足接口约定。
        position = dwOrigin switch
        {
            1 => position + dlibMove,   // STREAM_SEEK_CUR
            2 => length + dlibMove,     // STREAM_SEEK_END
            _ => dlibMove
        };
        if (plibNewPosition != IntPtr.Zero)
        {
            Marshal.WriteInt64(plibNewPosition, position);
        }
    }

    public void Stat(out STATSTG statstg, int grfStatFlag)
    {
        statstg = new STATSTG
        {
            type = 2, // STGTY_STREAM
            cbSize = length
        };
    }

    public void Clone(out IStream clone)
    {
        clone = new RemoteFileStream(source, length);
    }

    public void Write(byte[] pv, int cb, IntPtr pcbWritten) => throw new NotSupportedException();

    public void SetSize(long libNewSize) => throw new NotSupportedException();

    public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten) => throw new NotSupportedException();

    public void Commit(int grfCommitFlags) => throw new NotSupportedException();

    public void Revert() => throw new NotSupportedException();

    public void LockRegion(long libOffset, long cb, int dwLockType) => throw new NotSupportedException();

    public void UnlockRegion(long libOffset, long cb, int dwLockType) => throw new NotSupportedException();
}
