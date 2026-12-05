using System.Runtime.InteropServices;
using NextShare.Windows.Clipboard;

[TestClass]
public sealed class VirtualFileClipboardTests
{
    [TestMethod]
    public void FileDescriptorHasWindowsLayout()
    {
        // Windows 的 FILEDESCRIPTORW 固定 592 字节，结构体布局错了资源管理器就认不出条目。
        Assert.AreEqual(592, Marshal.SizeOf<VirtualFileClipboard.FileDescriptor>());
    }

    [TestMethod]
    public void GroupDescriptorStartsWithItemCount()
    {
        byte[] buffer = VirtualFileClipboard.BuildGroupDescriptor(
        [
            new VirtualFile("a.pdf", 1024),
            new VirtualFile("b.txt", 2)
        ]);

        Assert.HasCount(4 + 2 * 592, buffer);
        Assert.AreEqual(2u, BitConverter.ToUInt32(buffer, 0));
    }

    [TestMethod]
    public void DescriptorCarriesNameAndSize()
    {
        VirtualFileClipboard.FileDescriptor descriptor = ReadDescriptor(
            VirtualFileClipboard.BuildGroupDescriptor([new VirtualFile("报告 final.pdf", 3_833_193)]), 0);

        Assert.AreEqual("报告 final.pdf", descriptor.FileName);
        Assert.AreEqual((uint)(3_833_193L >> 32), descriptor.SizeHigh);
        Assert.AreEqual((uint)(3_833_193L & 0xFFFFFFFF), descriptor.SizeLow);
        Assert.AreNotEqual(0u, descriptor.Flags);
    }

    [TestMethod]
    public void SecondDescriptorIsAtNextStride()
    {
        byte[] buffer = VirtualFileClipboard.BuildGroupDescriptor(
        [
            new VirtualFile("first.bin", 1),
            new VirtualFile("second.bin", 2)
        ]);

        Assert.AreEqual("first.bin", ReadDescriptor(buffer, 0).FileName);
        Assert.AreEqual("second.bin", ReadDescriptor(buffer, 1).FileName);
    }

    private static VirtualFileClipboard.FileDescriptor ReadDescriptor(byte[] buffer, int index)
    {
        int stride = Marshal.SizeOf<VirtualFileClipboard.FileDescriptor>();
        IntPtr temp = Marshal.AllocHGlobal(stride);
        try
        {
            Marshal.Copy(buffer, 4 + index * stride, temp, stride);
            return Marshal.PtrToStructure<VirtualFileClipboard.FileDescriptor>(temp);
        }
        finally
        {
            Marshal.FreeHGlobal(temp);
        }
    }
}
