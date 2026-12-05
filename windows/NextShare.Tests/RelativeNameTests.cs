using NextShare.Windows.Clipboard;

[TestClass]
public sealed class RelativeNameTests
{
    [TestMethod]
    [DataRow("Docs/report.pdf", "Docs\\report.pdf")]
    [DataRow("Docs\\sub\\a.txt", "Docs\\sub\\a.txt")]
    [DataRow("Docs//a.txt", "Docs\\a.txt")]
    [DataRow("../escape.txt", "escape.txt")]
    [DataRow("..\\..\\escape.txt", "escape.txt")]
    [DataRow("/abs/path.txt", "abs\\path.txt")]
    [DataRow("./x.txt", "x.txt")]
    public void RelativeNamesKeepStructureButDropTraversal(string input, string expected)
    {
        Assert.AreEqual(expected, VirtualFileClipboard.SanitizeRelativeName(input));
    }

    [TestMethod]
    public void EmptyNameFallsBackToFile()
    {
        Assert.AreEqual("file", VirtualFileClipboard.SanitizeRelativeName(""));
        Assert.AreEqual("file", VirtualFileClipboard.SanitizeRelativeName(".."));
        Assert.AreEqual("file", VirtualFileClipboard.SanitizeRelativeName("/"));
    }

    [TestMethod]
    public void LongNameIsTruncatedToDescriptorLimit()
    {
        // FILEDESCRIPTORW.cFileName 是 WCHAR[260]，超长会让 Shell 直接不认条目。
        string deep = string.Join('/', Enumerable.Repeat("abcdefghij", 40));

        string sanitized = VirtualFileClipboard.SanitizeRelativeName(deep);

        Assert.IsLessThanOrEqualTo(259, sanitized.Length);
        Assert.DoesNotEndWith("\\", sanitized);
    }
}
