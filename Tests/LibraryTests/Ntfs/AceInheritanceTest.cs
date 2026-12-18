using System.IO;
using DiscUtils;
using DiscUtils.Core.WindowsSecurity.AccessControl;
using DiscUtils.Ntfs;

namespace LibraryTests.Ntfs;

public class AceInheritanceTest
{
    // [MS-DTYP] 2.5.3.4.4. Null means no ACE, distinct from an effective ACE with only ID.
    [Theory]
    [InlineData("", null, null)]
    [InlineData("OI", "OIIOID", "ID")]
    [InlineData("OINP", null, "ID")]
    [InlineData("CI", "CIID", null)]
    [InlineData("CINP", "ID", null)]
    [InlineData("OICI", "OICIID", "ID")]
    [InlineData("OICINP", "ID", "ID")]
    [InlineData("OIIO", "OIIOID", "ID")]
    [InlineData("CIIO", "CIID", null)]
    [InlineData("OICIIOID", "OICIID", "ID")]
    public void ChildFlags(string parentFlags, string? directoryFlags, string? fileFlags)
    {
        var parent = new RawSecurityDescriptor($"O:SYG:BAD:(A;{parentFlags};FR;;;BU)");

        Assert.Equal(Expected(directoryFlags), Inherit(true));
        Assert.Equal(Expected(fileFlags), Inherit(false));

        string Inherit(bool isContainer) =>
            SecurityDescriptor.CalcNewObjectDescriptor(parent, isContainer).GetSddlForm(AccessControlSections.Access);

        static string Expected(string? flags) => flags == null ? "D:" : $"D:(A;{flags};FR;;;BU)";
    }

    [Fact]
    public void ObjectOnlyRightsReachFilesThroughDirectoriesWithoutGrantingDirectoryAccess()
    {
        using var image = new MemoryStream();
        var child = Path.Combine("parent", "child");
        var nested = Path.Combine(child, "nested");
        var file = Path.Combine(nested, "file");
        const string Parent = "O:SYG:BAD:(D;OI;FW;;;BU)(A;CI;FR;;;BA)(A;CINP;FX;;;SY)S:(AU;OICISAFA;FR;;;WD)";

        using (var ntfs = NtfsTestVolume.Format(image))
        {
            IFileSystem fs = ntfs;
            fs.CreateDirectory("parent");
            ntfs.SetSecurity("parent", new RawSecurityDescriptor(Parent));
            fs.CreateDirectory(nested);
            fs.OpenFile(file, FileMode.CreateNew, FileAccess.Write).Dispose();
        }

        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(Parent, Read("parent"));
        Assert.Equal("O:SYG:BAD:(D;OIIOID;FW;;;BU)(A;CIID;FR;;;BA)(A;ID;FX;;;SY)S:(AU;OICIIDSAFA;FR;;;WD)", Read(child));
        Assert.Equal("O:SYG:BAD:(D;OIIOID;FW;;;BU)(A;CIID;FR;;;BA)S:(AU;OICIIDSAFA;FR;;;WD)", Read(nested));
        Assert.Equal("O:SYG:BAD:(D;ID;FW;;;BU)S:(AU;IDSAFA;FR;;;WD)", Read(file));

        string Read(string path) => reopened.GetSecurity(path).GetSddlForm(AccessControlSections.All);
    }

    [Fact]
    public void ExplicitDirectoryDescriptorTakesPrecedence()
    {
        using var ntfs = FileSystemSource.NtfsFileSystem();
        ntfs.CreateDirectory("parent");
        ntfs.SetSecurity("parent", new RawSecurityDescriptor("O:SYG:BAD:(A;CI;FA;;;BA)"));
        var descriptor = new RawSecurityDescriptor("O:SYG:BAD:(A;;FR;;;BU)");
        var path = Path.Combine("parent", "child");

        ntfs.CreateDirectory(path, new NewFileOptions(null, null, descriptor));
        ntfs.CreateDirectory(path);

        Assert.Equal(descriptor.GetSecurityDescriptorBinaryForm(), ntfs.GetSecurity(path).GetSecurityDescriptorBinaryForm());
    }
}
