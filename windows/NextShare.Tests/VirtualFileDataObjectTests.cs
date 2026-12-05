using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using NextShare.Windows.Clipboard;

[TestClass]
public sealed class VirtualFileDataObjectTests
{
    private static readonly byte[] Payload = [1, 2, 3, 4, 5];

    private static VirtualFileDataObject Create()
    {
        return new VirtualFileDataObject(
            [new VirtualFile("报告.pdf", Payload.Length)],
            _ => new MemoryStream(Payload, writable: false));
    }

    [TestMethod]
    public void DescriptorFormatIsOfferedAndDelivered()
    {
        VirtualFileDataObject dataObject = Create();
        FORMATETC format = Descriptor();

        Assert.AreEqual(0, dataObject.QueryGetData(ref format));

        dataObject.GetData(ref format, out STGMEDIUM medium);
        try
        {
            Assert.AreEqual(TYMED.TYMED_HGLOBAL, medium.tymed);
            byte[] buffer = new byte[4 + 592];
            Marshal.Copy(medium.unionmember, buffer, 0, buffer.Length);
            Assert.AreEqual(1u, BitConverter.ToUInt32(buffer, 0));
        }
        finally
        {
            if (medium.unionmember != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(medium.unionmember);
            }
        }
    }

    [TestMethod]
    public void ContentsFormatDeliversReadableStream()
    {
        VirtualFileDataObject dataObject = Create();
        FORMATETC format = new()
        {
            cfFormat = VirtualFileDataObject.FormatFileContents,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = 0,
            ptd = IntPtr.Zero,
            tymed = TYMED.TYMED_ISTREAM
        };

        Assert.AreEqual(0, dataObject.QueryGetData(ref format));

        dataObject.GetData(ref format, out STGMEDIUM medium);
        Assert.AreEqual(TYMED.TYMED_ISTREAM, medium.tymed);

        // 这一层是整条链路最容易静默失效的地方：STGMEDIUM 里必须真的能拿回可读的 IStream。
        var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
        byte[] read = new byte[Payload.Length];
        stream.Read(read, read.Length, IntPtr.Zero);

        CollectionAssert.AreEqual(Payload, read);
        Marshal.Release(medium.unionmember);
    }

    [TestMethod]
    public void ContentsBeyondLastFileIsRejected()
    {
        VirtualFileDataObject dataObject = Create();
        FORMATETC format = new()
        {
            cfFormat = VirtualFileDataObject.FormatFileContents,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = 7,
            ptd = IntPtr.Zero,
            tymed = TYMED.TYMED_ISTREAM
        };

        Assert.AreNotEqual(0, dataObject.QueryGetData(ref format));
    }

    [TestMethod]
    public void PreferredDropEffectIsCopy()
    {
        VirtualFileDataObject dataObject = Create();
        FORMATETC format = new()
        {
            cfFormat = VirtualFileDataObject.FormatPreferredDropEffect,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            ptd = IntPtr.Zero,
            tymed = TYMED.TYMED_HGLOBAL
        };

        dataObject.GetData(ref format, out STGMEDIUM medium);
        try
        {
            byte[] effect = new byte[4];
            Marshal.Copy(medium.unionmember, effect, 0, 4);
            Assert.AreEqual(1u, BitConverter.ToUInt32(effect, 0));
        }
        finally
        {
            if (medium.unionmember != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(medium.unionmember);
            }
        }
    }

    private static FORMATETC Descriptor()
    {
        return new FORMATETC
        {
            cfFormat = VirtualFileDataObject.FormatFileGroupDescriptor,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            ptd = IntPtr.Zero,
            tymed = TYMED.TYMED_HGLOBAL
        };
    }
}
